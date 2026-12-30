---
type: Architecture Decision Record
title: "ADR-0160: A store per tenant on the SQL tier"
description: "On the SQL tier a tenant's data lives in a store of its own, a database on PostgreSQL and a file on SQLite, inside one instance: a tenant catalog on the configured database, provisioning as one resumable operation, the migration plan split into the catalog's and the tenant's steps by a property of the stream and run per store with the position recorded per tenant, a SQL session that has no database without an active, current tenant, a catalog session the compiler tells apart, the loop across tenants, suspend, export and erase; each framework store says where it lives; the same application runs as an instance per tenant with one tenant configured."
status: stable
---
# ADR-0160: A store per tenant on the SQL tier

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (the store per tenant is the only form, is in `Elarion.Tenancy`, and has the devices)
- Amends: [ADR-0143](0143-module-migration-streams.md) (a stream belongs to the catalog's set of steps or to the
  tenant's), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (each store says where it lives)
- Related: [ADR-0075](0075-ambient-tenant-scoping.md) (the tenant context, and the filter the EF tier keeps),
  [ADR-0154](0154-test-support-and-required-data.md) (required data as a step of the plan),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the database commands),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier), [The SQL tier](../sql-tier.md) (section 2.8, step 7),
  [spec 0033](../../specs/0033-sql-store-per-tenant.md)

## Context

Section 2.8 of [The SQL tier](../sql-tier.md) records the author's answer on tenancy: tenants are separated at the
data layer, a database or a file each, and the framework does the work that makes this the easy way. Three levels
exist (an instance per tenant, a store per tenant, rows per tenant); the second is the one the framework makes easy
and the documentation recommends, on the SQL tier only. The EF tier keeps its filter of ADR-0075 and gets nothing new.

Before this decision a host could route the scope's session to a tenant's data source with
`AddElarionSqlDatabase<T>()`, and nothing else: no list of tenants, no way to make a store, a migration plan that ran
on one database, a session that ran on whatever the router returned when no tenant was in scope, and framework
stores that did not say whether they belong to a tenant.

The scale tier bounds the design: one to ten nodes and one PostgreSQL server. Tenants number in the tens or the
hundreds; a node serves the ones that have requests.

## Decision

**A tenant catalog** is the configured database: the one `AddElarionPostgreSqlTenantStores(connectionString)` or
`AddElarionSqliteTenantStores(connectionString, directory)` names. It holds `elarion_tenants`, one row per tenant that
ever existed (id, state, location, display name, recorded position, dates), and `elarion_tenant_logins`, which tenants a
login may enter. The states are `Provisioning`, `Active`, `Suspended` and `Erased`. An erased tenant keeps its row
without its location, its name or its logins, and its id is never given out again. `ITenantCatalog` reads it;
`ITenantStores` changes it. The catalog also holds what belongs to no tenant: the framework stores below, and the
application's own tables in streams of the catalog's set.

**A tenant's store** is a database on the catalog's server, named `{catalog}_{tenantId}`, or a file
`{directory}/{tenantId}.db`. A tenant id is lowercase letters, digits, `-` and `_`, at most 40 characters, because it
names the store.

**Provisioning is one operation that resumes.** `ProvisionAsync(id)` records the tenant as provisioning with its
location, creates the database or the file unless it exists, runs the tenant's steps of the plan on it (the required
data of ADR-0154 included), records the position and marks the tenant active. Each part checks whether it is done, so a
call after a failure goes on from where the last stopped; an active tenant is returned as it is.

**The plan has two sets of steps, and a stream says which it belongs to**: `MigrationStream.Store` is
`MigrationStore.Tenant` by default, `MigrationStore.Catalog` for a stream of the catalog. The application's own stream
is the tenant's. A host with one database runs both sets there. On a store per tenant the host's `IMigrationRunner`
runs the catalog's set on the catalog and then the tenant's set on every active tenant's store, four at a time
(`TenantStoreOptions.MigrationConcurrency`), each step's scope inside its tenant, so that a code step's `ISqlSession`
is that store's. A tenant whose run failed is reported by name after the others ran, and the run fails, so a host that
migrates on start does not start until the operator migrates it again or suspends it. A suspended tenant is migrated
when it is activated.

**The catalog records where each store stands**: per stream of the tenant's set, the highest version applied, as text
(`=20260301`, `Contacts=3`). A node computes from its own plan which position it needs, and serves a tenant only when
the recorded position covers it, stream by stream. A recorded position is only ever raised: a node with the newer plan
raises it, and a node still on the older plan is covered by it, so a rolling deploy keeps serving.

**No tenant, no session.** On a store per tenant `ISqlDatabase` is scoped and routes to the scope's tenant. It refuses,
with `TenantStoreUnavailableException` and a `TenantStoreRefusal`, a scope with no tenant (`NoTenant`), a system scope
(`SystemScope`: on a store per tenant no store holds every tenant), a tenant the catalog does not know
(`UnknownTenant`), one that is not active (`NotActive`) and one whose store is behind the node's plan (`Behind`).
There is no fallback database. A scope that used one tenant's store and then enters another tenant is refused with
`TenantScopeViolationException`: a scope is one tenant's.

*Note (2026-12-28):* every command begins a unit of work, and it asked for the database first, so a command in no tenant was
refused even where it works on the catalog alone: an operator without a tenant could not block a device or cancel a job of the
application. Such a unit of work now begins without a transaction (`ISqlDatabase.HasDataSource`). The session refuses every
statement as before, also in a tenant the command enters after it began, because the statement would not be part of a
transaction the handler believes in; and a preview is refused (`IUnitOfWorkScope.RollsBack`), because nothing would be rolled
back. Rejected: `[NoTransaction]` on the operations of the packages, which would take the audit record out of the change's
transaction on a host with one database; and a unit of work on the catalog, which is the fallback database this decision rules
out.

**Two sessions the compiler tells apart.** The statement surface moves to `ISqlStatementSession`; `ISqlSession` (the
tenant's store, the unit of work) and `ISqlCatalogSession` (the catalog) both derive from it, and neither converts to
the other. A statement extension takes `ISqlStatementSession`, so the same generated statements run on both; a
service that asks for `ISqlCatalogSession` cannot be handed the tenant's session, and the other way round.
`ISqlCatalogDatabase` gives one-shot sessions on the catalog, as `ISqlDatabase` does on the store. On a host with one
database the two are the same session, in the same transaction; on a store per tenant the catalog session is a session
of its own, outside the request's unit of work, and each statement commits by itself.

**Each node keeps a copy of the catalog** to route without a catalog read per request: read in full on first use,
again in the background once older than `CatalogRefreshInterval` (ten seconds), and at once when a scope asks for a
tenant the copy does not know (at most once a second). A lifecycle operation updates the copy of the node it ran on at
once; other nodes learn of it within the interval.

**A pool per store, small, opened on first use and closed when idle.** A node opens a tenant's data source on the first
scope that needs it and disposes it once no scope used it for `PoolIdleTimeout` (five minutes). On PostgreSQL the pool
holds at most four connections (`PostgreSqlTenantStoreOptions.MaxPoolSize`) and closes idle ones after a minute. A
suspension and an erasure close the tenant's pool on their node. Once a node serves hundreds of tenants at once, the
documentation puts a pooler (PgBouncer in transaction mode) in front of the server; only the connections that serve a
tenant go through it ([ADR-0320](0320-only-the-connections-that-serve-a-tenant-go-through-a-pooler.md)).

**The loop across tenants** is `ITenantLoop.ForEachTenantAsync(work, options)`: the active tenants as the catalog lists
them now, a scope inside each, `MaxConcurrency` at a time (four), one `TenantRunResult` per tenant with the exception of
each that failed; a failure does not stop the others, a cancellation stops the loop.

**The lifecycle is three operations on one store.** `SuspendAsync` keeps the store and stops serving it;
`ActivateAsync` migrates it and serves it again. `ExportAsync` writes the whole store to a stream with the database's
own tool: `pg_dump` as a plain SQL script on PostgreSQL (the dump tool is configurable), `VACUUM INTO` as a database
file on SQLite. `EraseAsync` marks the tenant erased first, so that no node serves it while it goes, drops the
database (`DROP DATABASE … WITH (FORCE)`) or deletes the file with its journal files, and then removes the location,
the name and the logins from the catalog; a call after a failure completes it.

**Each framework store says where it lives**, by its stream's `Store`:

| Where | Stores | Why |
|---|---|---|
| Catalog | scheduler claims, role leases, app passwords, device identity (keys and pairing codes), the tenant catalog | They belong to a node or to a login, not to one tenant, and they are read before a tenant is known |
| Tenant | outbox, idempotency keys, audit trail, settings, web push subscriptions, resource grants, WebDAV collections and objects, blobs and staged uploads, actor snapshots | They commit with the tenant's data, in its unit of work |

The catalog's stores open their sessions on `ISqlCatalogDatabase`; on a host with one database that is the same
database as before.

*Note, after acceptance:* the table placed the Web Push VAPID key pair in the tenant's set with the subscriptions. It
is one pair per application, read without a tenant, so it now has a catalog stream of its own,
`Elarion.WebPush.Keys` ([ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) found it).

*Note (2026-12-08):* actor snapshots moved from the tenant's set to the catalog's: an actor's identity has no tenant, so
its snapshot is the application's ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).

**An instance per tenant is configuration.** With `TenantStoreOptions.Tenant = "acme"` the configured database is that
tenant's store and the catalog both, every scope is inside the tenant (the tenant resolver is fixed), the catalog
session is the scope's session, the plan runs both sets on the one database and records the tenant as active on the
first start, and no other tenant can be provisioned or the tenant erased. The application's code, its schema and its
streams do not change between the two levels.

**The database commands run on one database.** `db snapshot` and `db dump` build a throwaway database with the whole
plan; a store per tenant registers a `OneDatabaseRegistration` that puts the copied services back on one database for
them, so both sets of steps run there and the snapshot holds every table.

**Packages.** `Elarion.Sql.Tenancy` holds the database-neutral part (catalog, router, plan per store, loop, lifecycle)
and depends on `Elarion` (the tenant context), `Elarion.Sql` and `Elarion.Migrations`. The provider halves live in the
provider packages, which reference it: `AddElarionPostgreSqlTenantStores` in `Elarion.Sql.PostgreSql`,
`AddElarionSqliteTenantStores` in `Elarion.Sql.Sqlite`. `ISqlCatalogSession`, `ISqlCatalogDatabase` and
`ISqlStatementSession` are in `Elarion.Sql`; `MigrationStore`, `MigrationPosition` and `MigrationRunnerFactory` in
`Elarion.Migrations`.

The following details are decided here as revisable:

- **The step set is a property of the stream**, not of each step. A step belongs to a stream already; a module that
  has tables in both stores has two streams. Rejected: an attribute per step, which lets one stream's history live in
  two stores.
- **The position is the highest version per stream**, not a fingerprint of the plan. Rejected: a hash of the plan,
  which an older node cannot compare with a newer one, so a rolling deploy would refuse every tenant on one of them.
  Rejected too: a table of positions per stream and tenant; one text column per tenant is enough to compare.
- **A failed tenant fails the host's run.** Rejected: starting with the tenant left behind and refused, which hides a
  broken store until a request arrives. The operator suspends the tenant to start without it.
- **The catalog session on a store per tenant commits per statement.** Rejected: a second participant in the request's
  unit of work, which cannot be atomic across two databases anyway and invites believing it is. Rejected too: a second
  connection on a host with one database, which waits on SQLite's write lock behind the request's own transaction.
- **The router refuses a system scope** rather than picking a store. A job that spans tenants uses the loop.
- **A refusal is a fault, not a declared error.** A request that reaches a suspended tenant is a routing mistake of the
  application; one that wants to tell a person reads the catalog first.
- **The provider packages reference `Elarion.Sql.Tenancy`.** Rejected: `Elarion.Sql.Tenancy.PostgreSql` and
  `.Sqlite` packages, two packages for a registration call each; and the seam in `Elarion.Sql` with the application
  wiring the provider into the neutral call, one more line in every host. A host on the framework references `Elarion`
  anyway.
- **No hosted service.** The copy of the catalog refreshes on use, and idle pools are swept on use; a node that serves
  nobody holds no connection, because the provider's own pool closes idle ones.

## What is not built

> **Note (2026-12-07):** the first item below, the framework's background work on tenant stores, is superseded by
> [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md): the outbox's delivery, the purges and the
> sweeps run in every tenant store through the loop across stores. Actor snapshots stay refused and settings change
> notifications from a tenant store stay not built, for the reasons ADR-0164 gives.

The core is built: the catalog, provisioning, the plan per store, the fail-closed session, the distinct session types,
the loop, suspend, export and erase, and the placement of the stores. Not built, each a decision of its own when an
application needs it:

- **The framework's background work on tenant stores.** The outbox's delivery, the idempotency keys' purge, the audit
  trail's retention and the actor snapshot store run without a tenant, so on a store per tenant they are refused, log
  the refusal and deliver or purge nothing. An outbox per tenant store
  needs a dispatcher that visits the stores (the open question of section 6 of the SQL tier page).
- **Settings change notification across nodes.** The PostgreSQL change source listens on the catalog; a change written
  in a tenant's store notifies nothing there. Each node still reads its own writes. *Since built:* the write is
  announced on the catalog after its commit ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **A test fixture for a store per tenant.** `Elarion.Testing.Sql` leases one database; tests of a tenant-aware host
  provision tenants themselves. *Since built:* `TenantStoreTestFixture` leases a catalog with the declared tenants'
  stores beside it ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **`db status` and `db migrate` per tenant.** The commands run the host's runner, which migrates every tenant, and
  report the catalog; a status per tenant is `ITenantCatalog.ListAsync` and each tenant's recorded position. *Since
  built:* the commands take `--tenant <id>`, `--all-tenants` and `--catalog`, and without one cover the catalog and
  every active tenant ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **Stores on several servers.** Every tenant's database is on the catalog's server; a location is a database name. A
  location that names a server is the next step when an application must move a tenant. *Out of scope:* beyond the
  scale tier of one PostgreSQL server ([ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md)).
- **Identity in the catalog.** The catalog maps a login to tenants; where the login itself lives (ASP.NET Identity's
  tables) is the application's choice, in a stream of either set.
- **The EF tier** gets nothing new; its filter of ADR-0075 stays.

## Consequences

- An application keeps one schema without a tenant column and the same handlers at both levels; a request scope that
  has a tenant reaches its store, and one without fails closed.
- Breaking: the statement extensions take `ISqlStatementSession`; code that calls them is unaffected, and code that
  implemented `ISqlSession` itself implements the base too. A scope's `ISqlCatalogSession` exists on every host.
- A node holds up to four connections per tenant it is serving at the moment, plus the catalog's pool. Ten nodes that
  each serve fifty tenants at once can hold two thousand connections; the documentation names the pooler before that.
- A provisioning creates a database: the login needs `CREATEDB` on PostgreSQL.
- A host's start migrates every active tenant; with hundreds of tenants a deploy's start takes that long, four at a
  time.

## Rejected alternatives

- **A schema per tenant on PostgreSQL** (`django-tenants`). It shares one pool, which is cheaper, but it cannot be moved
  to another server, which the author asks of the level, and `search_path` routing leaks on a mistake.
- **Rows per tenant on the SQL tier**, with PostgreSQL row-level security. It stays a recipe for an application whose
  tenants are many and small; on SQLite nothing enforces it.
- **A store per tenant on the EF tier too.** The author's answer keeps the EF tier as it is.
- **Routing through `AddElarionSqlDatabase<T>()` alone**, the application's router. It has no catalog, no plan per store
  and no refusal, and every application would write them.
- **A per-tenant `IServiceProvider` (a child container per tenant).** Every singleton of the framework would exist once
  per tenant; the scope is already the unit that carries the tenant.
