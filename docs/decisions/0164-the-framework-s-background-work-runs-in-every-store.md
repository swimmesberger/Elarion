---
type: Architecture Decision Record
title: "ADR-0164: The framework's background work runs in every store"
description: "Under a store per tenant, the framework's background workers whose store lives in the tenant store (the outbox's delivery and retention, the idempotency keys' purge, the audit trail's retention, the blob and staged-upload sweeps, the settings' re-protection) run each unit of their work through one seam, the loop across stores (IStoreLoop): a host with one database registers none and a worker runs once, as before; Elarion.Sql.Tenancy registers one that runs the work in every tenant store the node serves, four at a time, with scopes inside the tenant and one result per tenant. One outbox cycle visits every tenant. Actor snapshots stay refused, because an actor has no tenant; settings change notifications from a tenant store stay not built."
status: stable
---
# ADR-0164: The framework's background work runs in every store

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (its code is in `Elarion.Tenancy`)
- Amends: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the first item of its "What is not built")
- Related: [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the stores on the session),
  [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) and [ADR-0073](0073-leased-work-rows.md) (the outbox's
  delivery and claim), [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier),
  [The SQL tier](../sql-tier.md) (section 2.8 and the open question on the outbox),
  [spec 0033](../../specs/0033-sql-store-per-tenant.md)

## Context

ADR-0160 put the outbox, the idempotency keys, the audit trail, the settings, blobs and staged uploads and the actor
snapshots in each tenant's store, and made the scope's `ISqlSession` refuse a scope without a tenant. The workers that
keep those stores run in the background, on a scope of their own without a tenant. Under a store per tenant every one
of them was refused: the outbox's worker logged "Outbox delivery cycle failed" on every poll and delivered nothing, and
the purges purged nothing. ADR-0160 listed this as not built.

The workers live in packages that may not know tenants. `Elarion.Messaging.Outbox`, `Elarion.Idempotency.PostgreSql`
and `Elarion.Auditing.PostgreSql` reference `Elarion` core; `Elarion.Blobs` and `Elarion.Settings.DataProtection` only
the contracts. None may reference `Elarion.Sql.Tenancy`, and core must not either.

The scale tier bounds the cost: one to ten nodes, one PostgreSQL server, tenants in the tens to the low hundreds.

## Decision

**One seam, the loop across stores.** `IStoreLoop` in `Elarion.Abstractions` (`Elarion.Abstractions.MultiTenancy`) has
one method, `ForEachStoreAsync(work, cancellationToken)`. The work is handed a scope factory and returns nothing; the
call returns one `TenantRunResult` per store. A framework worker runs each unit of its work through it: a delivery
cycle, a purge, a sweep.

**A host with one database registers none, and that is the default.** The workers take the seam as an optional
constructor parameter. Without it a worker runs its work once with the application's own scope factory, and an
exception reaches the worker's own handling, so its behavior, its log and its cost are what they were: one null check
per cycle. The branch is one internal helper (`EveryStore`), compiled into each worker package from `src/Shared`, as the
stores' shared code is.

**`Elarion.Sql.Tenancy` registers it for a store per tenant.** `TenantStoreLoop` runs the work once in every tenant
store this node serves, `TenantStoreOptions.BackgroundConcurrency` at a time (four), through the same loop as
`ITenantLoop` and the migration plan: bounded concurrency, one result per tenant, a failure that does not stop the
others, a cancellation that stops the loop. The tenants come from the node's copy of the catalog, not from a catalog
read, because the outbox asks every second; the copy is at most `CatalogRefreshInterval` old. A tenant that is not
active, or whose store is behind this node's plan, is left out, because a request for it would be refused too. An
instance for one tenant registers no loop: its one database is its tenant's, and every scope is inside the tenant.

**The work is handed a scope factory, not a scope.** Each scope it creates is inside the store's tenant
(`TenantScopedServices`). The outbox opens one scope to claim and one per message to deliver; the consumer's scope is
inside the tenant whose outbox holds the message, so a consumer writes to the store the event was published in, and
its inbox record lands there.

**A failure is the tenant's.** A tenant whose work throws is logged by the worker with what failed and the tenant
("Outbox delivery cycle failed in the store of tenant globex"); the others go on, and the next cycle tries it again. A
failure of the loop itself (the catalog cannot be read on the first use) fails the cycle as a whole, as a database error
did before.

**The workers.** In the tenant store, and now run through the loop: the outbox's delivery and its retention purge
(`Elarion.Messaging.Outbox`), the idempotency keys' purge (`Elarion.Idempotency.PostgreSql`), the audit trail's
retention (`Elarion.Auditing.PostgreSql`), the blob and the staged-upload garbage collectors (`Elarion.Blobs`) and the
settings' re-protection at start (`Elarion.Settings.DataProtection`). In the catalog, and unchanged: the scheduler claims'
purge and the role leases' heartbeat. Application scheduled jobs are unchanged: a job works across tenants with
`ITenantLoop`.

**The outbox's cadence is one cycle that visits every tenant.** Every `PollingInterval` (one second) a cycle visits
every tenant store the node serves, four at a time, and drains each: a full batch is claimed again at once, until a
batch comes back short. The retention purge runs in every store once per `PurgeInterval`. An idle poll is one indexed
probe per tenant: a hundred tenants are a hundred probes a second per node that runs the worker.

**Actor snapshots stay refused.** An actor's identity is its name and its key, its placement and its home lease are
the cluster's, and the snapshot store is a singleton that opens a session of its own per operation. An actor has no
tenant, so there is no store to run its snapshot access in, and an actor with `IActorState` fails its activation under
a store per tenant (`TenantStoreUnavailableException`, `NoTenant`); an actor without state works. Giving an actor a
tenant changes its identity, its placement and its facade, a decision of its own. Putting the snapshots in the catalog
was rejected below.

> **Note (2026-12-08):** superseded by [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md): actor snapshots
> live in the catalog, the alternative rejected below, because an actor's state is the application's by its identity.

**Settings change notifications from a tenant store stay not built.** A watch token is keyed by scope and key, without a
tenant; the PostgreSQL change source issues `pg_notify` on the write's session, which is the tenant's database, while
the listener listens on the catalog. Making it work needs the tenant in the payload and in the watch's identity and a
notification on the catalog after the tenant's commit. Each node still learns of its own writes in process.

> **Note (2026-12-08):** built by [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md): a write in a tenant
> store is announced on the catalog after its commit, and the watch stays without a tenant.

The following are decided here as revisable:

- **The seam's default is its absence**, not a registered implementation. Rejected: a default `IStoreLoop` in core that
  every host registers, which `Elarion.Blobs` and `Elarion.Settings.DataProtection` cannot reach without a reference to
  core, and which every host with one database would carry for nothing.
- **`TenantRunResult` moves to `Elarion.Abstractions.MultiTenancy`**, so that both loops give the same result. Rejected:
  a second record of the same shape for the loop across stores.
- **The tenants are the node's copy, the served ones.** Rejected: the catalog read of `ITenantLoop`, a catalog query
  per worker per second on every node; and every active tenant, whose store behind this node's plan would log a refusal
  every second during a deploy.
- **One cycle visits every tenant at the worker's interval.** Rejected: a `LISTEN` connection per tenant database, which
  holds one more connection per tenant per node and has no counterpart on SQLite, while the outbox has no notification
  today; and a per-tenant back-off with a wake-up in process on publish, which needs an after-commit hook from the bus
  and delays a message published on another node. Either is the next step when the probes or the connections cost too
  much.

## Consequences

- Under a store per tenant the outbox delivers, the purges purge and the sweeps sweep in every tenant store a node
  serves, and a failing tenant is logged by name without holding up the others. A host with one database is unchanged.
- On PostgreSQL the outbox's worker keeps one connection open per tenant per node that runs it, because it uses each
  tenant's pool every second, before its idle timeout: a hundred tenants on three nodes are three hundred connections.
  The documentation names the levers: a longer `PollingInterval`, `OutboxOptions.RunDeliveryWorker = false` on all but a
  few nodes, and a pooler in transaction mode, as ADR-0160 already does for requests.
- A sweep whose provider is not in the tenant store (blobs on Azure, an in-memory staged-upload store) runs once per
  tenant: the deletes are idempotent, so the cost is repeated work, not wrong work.
- Breaking for code written against the unreleased `Elarion.Sql.Tenancy`: `TenantRunResult` is in
  `Elarion.Abstractions.MultiTenancy`.

## What is not built

- **Actor snapshots under a store per tenant**, and with them a tenant identity for actors (above). *Since built:*
  the snapshots live in the catalog, and actors keep no tenant
  ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **Settings change notifications across nodes from a tenant store** (above). *Since built:* the write is announced
  on the catalog after its commit ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **The Web Push VAPID key** is one key per application in a stream of the tenant's set, read on a scope without a
  tenant: under a store per tenant its warm-up logs a warning and the provider is refused. Its placement is a
  correction of ADR-0160's table, not background work. *Since corrected:* the key pair has a catalog stream of its
  own, `Elarion.WebPush.Keys`, and is read on the catalog session.
- **The in-memory integration bus** delivers after commit on a scope without the publisher's tenant. Under a store per
  tenant the outbox is the integration tier; a host that keeps the in-memory bus there has consumers without a tenant.
  *Since built:* the bus carries the publisher's tenant, and its consumers run inside it
  ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).

## Rejected alternatives

- **Each worker learns tenants**: a reference from every worker package to `Elarion.Sql.Tenancy`, which the dependency
  rules forbid for core and the contracts, and five copies of the loop.
- **The worker gets `ITenantLoop`**: it hands one scope per tenant, while the outbox needs a scope per message inside
  the tenant, and it reads the catalog on every call.
- **A hosted service per tenant**, started and stopped as tenants come and go: a timer and a task per tenant per worker,
  and lifecycle code the loop does not need.
- **Actor snapshots in the catalog**, where an actor without a tenant could keep its state: a tenant's data would sit
  outside its store, where its export misses it and its erasure leaves it. *Reversed by
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md):* an actor's state is the application's by its
  identity, and an actor that holds one tenant's state carries the tenant in its key.
