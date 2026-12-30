---
type: Specification
title: "Spec 0037: the gaps of a store per tenant"
description: "What a developer gets once the gaps a store per tenant left are closed: actor snapshots in the tenant catalog, settings change notifications from a tenant store on every node, the in-memory integration bus that carries the publisher's tenant, a test fixture with a catalog and tenant stores per test worker, and database commands that target one tenant, every tenant or the catalog."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T09:00:00Z }
status: stable
---
# Spec 0037: the gaps of a store per tenant

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): the commands name a store: `--store`, `--all-stores` and `--own-store`.

This spec closes what [spec 0033](0033-sql-store-per-tenant.md) and
[ADR-0164](../docs/decisions/0164-the-framework-s-background-work-runs-in-every-store.md) listed as not built. The
baseline is the published page [A store per tenant](../docs/capabilities/tenant-stores.mdx). Why, and what was rejected,
is in [ADR-0166](../docs/decisions/0166-the-gaps-of-a-store-per-tenant-are-closed.md).

## Intent

A developer runs an application with a store per tenant and uses everything the framework offers on a host with one
database: an actor keeps its state in a snapshot, a settings change made in one tenant reaches the watchers on every
node, a consumer of the in-memory integration bus runs in the tenant of the code that published the event, a test of
the application starts with a catalog and the tenants it declares, each store clean, and an operator migrates, checks,
seeds or resets one tenant's store, every tenant's or the catalog from the command line.

## User scenarios

### Keep an actor's state under a store per tenant (P1)

An application on a store per tenant has a stateful actor.

- Given a host on `AddElarionTenantStores(PostgreSqlTenantStores.On(…))` with `Elarion.Actors.PostgreSql`, when an actor with
  `IActorState` writes its state from a turn that has no tenant, then the write succeeds, the snapshot is a row of the
  catalog, and no tenant's store holds the snapshot table.
- Given the plan of that host, when it runs, then the actor stream's steps run on the catalog and not on a tenant's
  store.
- Given a host with one database, when an actor writes its state, then the snapshot is a row of that database, as
  before.

### Announce a settings change from a tenant store (P1)

A tenant's administrator changes a setting while several nodes serve the tenant.

- Given a host on a store per tenant with the PostgreSQL change source on the catalog, when a scope inside `acme` writes
  a setting outside a transaction, then a watch of that setting fires.
- Given the same host, when the write runs inside the scope's unit of work, then nothing is announced before the commit,
  the watch fires after it, and nothing is announced when the unit of work rolls back.
- Given a host with one database, when a setting is written inside a transaction, then the notification is sent on the
  write's own session, as before.

### Deliver an in-memory integration event in the publisher's tenant (P2)

- Given a host with the in-memory integration bus and the tenant context, when a scope inside `acme` publishes an
  integration event and commits, then its consumer runs in a scope whose tenant is `acme`.
- Given a publisher without a tenant, when it publishes, then the consumer's scope has no tenant.

### Test an application on a store per tenant (P1)

A developer tests a host that keeps a store per tenant.

- Given a `TenantStoreTestFixture` declaring `acme` and `globex` on SQLite, when it is initialized, then the catalog is
  migrated, both tenants are active, and each store holds the tenant's tables and required data.
- Given a test that wrote to `acme`'s store, provisioned a tenant `initech` and suspended `globex`, when the fixture
  resets, then `acme`'s store holds only its required data, `globex` is active, and `initech` is unknown to the catalog,
  its store gone.
- Given a test scope inside `acme`, when it writes and ends, then the write is rolled back.
- Given the same fixture on PostgreSQL, when it is initialized, then each tenant's store is a database beside the leased
  catalog, dropped with it.

### Run the database commands on one tenant, every tenant or the catalog (P2)

An operator works with a host that keeps a store per tenant.

- Given a host whose newer plan has a pending tenant step, when `db status --store acme` runs, then it lists the
  pending step of `acme` and exits with 1; `db migrate --store acme` applies it on `acme`'s store only and records its
  position; `db status` without an option then lists the catalog and the other tenants' pending steps.
- Given the same host, when `db migrate --all-stores` runs, then every active tenant's store is migrated and the
  catalog is not; `db migrate --own-store` migrates the catalog only.
- Given seed data, when `db seed --store acme` runs, then each seed runs in a scope inside `acme`; with
  `--all-stores`, once inside every active tenant.
- Given `acme` with data, when `db reset --store acme` runs in Development, then `acme`'s store is dropped, created,
  migrated, and the tenant stays active; `db reset` without an option drops every tenant's store and the catalog, and
  migrates the catalog.
- Given a host with one database, when a command gets `--store`, `--all-stores` or `--own-store`, then it is refused
  as a usage error (exit code 2); likewise two of the options together, an unknown tenant (exit code 1), and
  `db reset --own-store`.

## Requirements

- **FR-001**: Under a store per tenant, an actor with `IActorState` MUST read and write its snapshot without a tenant,
  and the snapshot MUST live in the tenant catalog.
- **FR-002**: The actor snapshot stream MUST belong to the catalog's set of steps.
- **FR-003**: A settings write in a tenant store MUST fire the matching watches of the PostgreSQL change source on every
  node, after the write's transaction commits and never when it rolls back.
- **FR-004**: A settings write whose session is the catalog's MUST keep the notification inside the write's transaction.
- **FR-005**: The in-memory integration bus MUST run an event's consumers in a scope inside the tenant the publisher
  was in, and in a scope without a tenant when the publisher had none.
- **FR-006**: `Elarion.Testing.Sql` MUST provide a fixture that leases a tenant catalog per test worker, provisions the
  tenants a test class declares, and gives each test a clean state in which exactly the declared tenants exist, active,
  with emptied stores holding their required data.
- **FR-007**: The fixture MUST open test scopes inside a tenant that roll back, and MUST drop the tenant stores with
  the catalog they belong to.
- **FR-008**: `db migrate`, `db status`, `db seed` and `db reset` MUST accept `--store <id>`, `--all-stores` and
  `--own-store` on a host that keeps a store per tenant, and MUST refuse them on a host with one database.
- **FR-009**: `db migrate --store` MUST record the tenant's new position in the catalog.
- **FR-010**: Without a target option, `db migrate` and `db status` on a store per tenant MUST cover the catalog and
  every active tenant, and `db reset` MUST drop every tenant store before it resets the catalog.
- **FR-011**: The documentation MUST name tenant stores on more than one database server as out of scope.

## Success criteria

- **SC-001**: Every feature a host with one database offers works under a store per tenant, with the differences the
  documentation names.
- **SC-002**: A test class of a tenant-aware application declares its tenants in one line and provisions nothing by hand.
- **SC-003**: An operator acts on one tenant's store without touching another's.

## Out of scope

- Tenant stores on more than one database server (beyond the scale tier of ADR-0025).
- A tenant identity for actors: an actor's key separates the tenants whose state it holds.
- Narrowing settings watches by tenant.
- `db snapshot` and `db dump` per tenant: they run the whole plan on one throwaway database.

## Decisions

- [ADR-0166](../docs/decisions/0166-the-gaps-of-a-store-per-tenant-are-closed.md): the gaps of a store per tenant are
  closed.
- [ADR-0160](../docs/decisions/0160-a-store-per-tenant-on-the-sql-tier.md) and
  [ADR-0164](../docs/decisions/0164-the-framework-s-background-work-runs-in-every-store.md): the store per tenant and its
  background work.
