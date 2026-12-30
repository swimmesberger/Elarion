---
type: Architecture Decision Record
title: "ADR-0166: The gaps of a store per tenant are closed"
description: "What ADR-0160 and ADR-0164 left out of a store per tenant is built: actor snapshots live in the tenant catalog, because an actor's identity has no tenant; a settings write in a tenant store is announced after its commit on the catalog, where each node's one LISTEN connection hears it; the in-memory integration bus carries the publisher's tenant to the consumer's scope; Elarion.Testing.Sql leases a catalog with tenant stores per test worker (TenantStoreTestFixture); the database commands take --tenant, --all-tenants and --catalog. Tenant stores on more than one database server stay out, beyond the scale tier."
status: stable
---
# ADR-0166: The gaps of a store per tenant are closed

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (the commands name a store)
- Amended by: [ADR-0309](0309-an-actor-is-live-memory-of-one-process.md) (actor snapshots, and with them their place in the
  catalog, go)
- Amends: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (its "What is not built"),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (actor snapshots, settings change
  notifications and the in-memory bus, and its rejected alternative "Actor snapshots in the catalog")
- Related: [ADR-0047](0047-actor-state-snapshotting.md) (actor snapshots), [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md)
  (the database commands), [ADR-0154](0154-test-support-and-required-data.md) (the test fixture),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier), [spec 0037](../../specs/0037-tenant-store-gaps.md)
- Amended by: [ADR-0300](0300-the-nodes-of-a-host-share-one-channel.md) (a settings change in a tenant store is a hint sent after the commit)

## Context

A store per tenant (ADR-0160) and the framework's background work in every store (ADR-0164) left five things out, each
listed as not built:

- An actor with `IActorState` failed to activate under a store per tenant: the snapshot store lived in the tenant's
  set of steps, and an actor has no tenant.
- A settings write in a tenant store notified no other node: the PostgreSQL change source issues `pg_notify` on the
  write's session, which is the tenant's database, while every node listens on the catalog.
- The in-memory integration bus delivered after commit on a scope without the publisher's tenant, so a consumer had
  no tenant store.
- The test fixture of `Elarion.Testing.Sql` leased one database; a test of a tenant-aware host provisioned its tenants
  by hand, and could not reset them between tests.
- The database commands ran on the configured database, the catalog; there was no way to migrate, check, seed or reset
  one tenant's store.

The scale tier bounds every answer: one to ten nodes, one PostgreSQL server, tenants in the tens to the low hundreds.

## Decision

**Actor snapshots live in the tenant catalog.** The `Elarion.Actors` stream belongs to the catalog's set
(`MigrationStore.Catalog`), and the snapshot store opens its sessions on `ISqlCatalogDatabase`. An actor's identity is
its name and its key; one activation per key serves every caller, of whatever tenant, and its turn runs on no caller's
scope. Its state is the application's by construction, and the catalog is where the application's data that belongs to
no tenant lives. On a host with one database the catalog is that database, so nothing moves; on an instance per tenant
it is the tenant's own database. An actor whose state is one tenant's (a per-client coordinator) carries the tenant in
its key, and the application clears its state (`ClearStateAsync`) when it erases the tenant: a tenant's export and
erasure do not reach the catalog. This reverses the rejected alternative of ADR-0164, which kept a tenant's data out of
the catalog at the price of every stateful actor; the actors that exist (a quote per symbol, a dunning coordinator per
client keyed by a `Guid`) keep working, and the second documents the key.

**A settings write in a tenant store is announced on the catalog, after its commit.** Each node keeps its one `LISTEN`
connection on the catalog. The PostgreSQL notifier tells a write on the catalog's database from one on a tenant store by
the scope's sessions: on a host with one database, and on an instance per tenant, the catalog session is the write's
session, and the notification stays `pg_notify` in the write's own transaction, as before. Otherwise the write's session
is a tenant store's; the notifier defers the announcement until that session commits (dropped on a rollback, and on a
rollback to a savepoint taken before the write), exactly as the in-process notifier does, and then publishes it through
the change source's own connection, which is the catalog's. A watch stays keyed by scope and key prefix, without a
tenant: a change in one tenant fires the matching watches of every tenant on every node, and each re-reads its own
value. The announcement is best-effort, as the in-process path is: a node that dies between the tenant's commit and the
`pg_notify` loses it, and the next reconnect of a listener fires every watch.

**The in-memory integration bus carries the tenant.** The bus records the publisher's tenant (`ITenantContext.TenantId`)
on the envelope at publish time, and the delivery scope enters it before the consumers run, as the outbox's delivery
scope is inside the tenant whose store held the message. A publisher in no tenant, or in a system scope, records none,
and its consumers run without one, as before. A host without the tenant context is unchanged.

**A test fixture for a store per tenant.** `TenantStoreTestFixture` in `Elarion.Testing.Sql` derives from
`ElarionTestFixture`: the leased database is the tenant catalog, the fixture declares its tenants, and the tenant stores
live beside the catalog (a database `{catalog}_{tenant}` on the test server, files in
`ElarionTestDatabase.TenantDirectory` for SQLite), dropped with it. A reset returns the catalog to the declared tenants,
each active with an emptied store and its required data written again; a tenant a test provisioned is dropped and
forgotten, so its id can be provisioned again. A test scope (`BeginScopeAsync(tenantId, user)`) is inside one tenant and
rolls back; `RunInScopeAsync(tenantId, …)` commits. The database pool and the reuse of migrated databases are the base
fixture's.

**The database commands target a tenant, every tenant, or the catalog.** `db migrate`, `db status`, `db seed` and
`db reset` take one of `--tenant <id>`, `--all-tenants` (every active tenant) and `--catalog`; on a host with one
database each is refused as a usage error. Without one, a command covers the host as a whole: `db migrate` and
`db status` the catalog and then every active tenant, `db seed` the seeds on scopes without a tenant (a seed enters the
tenants it fills itself), and `db reset` drops every tenant store the catalog records before it drops and migrates the
catalog. `db reset --catalog` is refused: it would forget the tenants and leave their stores. `db snapshot` and `db dump`
stay on one throwaway database. `ITenantStoreMigrator` grows what the commands need: the active tenants, a
`TenantStoreTarget` per tenant (its runner, which records the position, its scoped services, its database tools, and a
reset of its store), and the drop of every store. `ITenantStoreProvider` grows `CreateTools(location, dataSource)`.

The following details are decided here as revisable:

- **The notifier tells the databases apart by the scope's sessions**, not by comparing connection strings or by a
  registration flag. Rejected: comparing the database names of the two connections, which a pooler or a host alias
  defeats; and a flag the tenant package sets, one more coupling between the settings packages and `Elarion.Sql.Tenancy`.
- **Watches stay without a tenant.** Rejected: the tenant in the watch's identity and in the payload, which changes the
  contract of every change source and of every watcher that has no tenant (the configuration provider, the scheduler)
  to save a re-read.
- **The bus does not carry a system scope.** A system scope is a declaration of the code that opens it; a consumer that
  spans every tenant opens its own.
- **The fixture keeps the declared tenants' stores and empties them** between tests, rather than erasing and
  provisioning them again: a database creation and a migration per tenant per test is the cost the base fixture's pool
  exists to avoid.
- **The option names** are `--tenant`, `--all-tenants` and `--catalog`, one at a time. Rejected: a repeatable
  `--tenant`, which no case asked for; and `--tenants`, which reads as a list.
- **The commands visit the tenants one after the other and stop at the first failure**, which they name, so that the
  output reads per database. Rejected: the host's concurrent run of the plan (`MigrationConcurrency`), whose output
  interleaves; it stays the start's and `ITenantStores.MigrateAllAsync`'s.

## Consequences

- Under a store per tenant an actor with `IActorState` activates, and its snapshot is a catalog row; a tenant's export
  and erasure do not include it.
- A settings change made in a tenant store reaches every node's watchers through the catalog; one more `pg_notify` on the
  catalog per write, on the change source's pool. Watchers of other tenants re-read a value that did not change.
- A consumer of the in-memory bus runs in the publisher's tenant, so under a store per tenant it writes to that
  tenant's store.
- A test of a tenant-aware host declares its tenants instead of provisioning them, and tests of one class share the
  stores; `Elarion.Testing.Sql` depends on `Elarion.Sql.Tenancy`.
- An operator migrates, checks, seeds or resets one tenant from the command line. Breaking for code written against the
  unreleased `Elarion.Sql.Tenancy`: `ITenantStoreProvider` and `ITenantStoreMigrator` have members more, and
  `db status` on a store per tenant now checks every active tenant as well as the catalog.

## Not built

- **Tenant stores on more than one database server.** Every tenant's database is on the catalog's server, and a
  location is a database name. Spreading tenants over servers is a step beyond the scale tier of ADR-0025 (one
  PostgreSQL server); an application that outgrows one server moves a tenant to an instance of its own, or replaces the
  store per tenant with a sharding layer.
- **A tenant identity for actors**, below.

## Rejected alternatives

- **A tenant identity for actors**: the tenant in the activation's identity, its placement and its facade, and a
  snapshot in the tenant's store. It changes `IActorSystem.Get`, the home lease and the generated relays, and multiplies
  the activations by the tenants, for the actors whose state is one tenant's, which a key already separates.
- **Actor snapshots refused under a store per tenant** (ADR-0164): it left stateful actors unusable at the level the
  documentation recommends.
- **A `LISTEN` connection per tenant database** on each node: one connection more per tenant per node, and nothing on
  SQLite; the catalog already has the one connection.
- **`pg_notify` on the catalog inside the tenant's transaction**, on a second connection: it announces a write that may
  still roll back.
- **The fixture as a new package** (`Elarion.Testing.Sql.Tenancy`): one class and a reference; ADR-0160 rejected
  packages that hold a registration call each for the same reason.
- **A `db tenant …` command group** beside `db`: every verb exists already, and the target is what differs.
