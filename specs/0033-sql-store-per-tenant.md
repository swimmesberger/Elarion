---
type: Specification
title: "Spec 0033: a store per tenant on the SQL tier"
description: "What a developer gets once the SQL tier keeps a store per tenant: a database per tenant on PostgreSQL and a file per tenant on SQLite inside one instance, a tenant catalog, provisioning that resumes, the migration plan run on the catalog and then on every tenant store, a SQL session that has no database without an active and current tenant, a catalog session the compiler tells apart, the loop across tenants, suspend, export and erase, framework stores that say where they live, the framework's background work in every tenant store, and the same application as an instance per tenant by configuration."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T22:00:00Z }
status: stable
---
# Spec 0033: a store per tenant on the SQL tier

This spec builds step 7 of [The SQL tier](../docs/sql-tier.md) (section 2.8). The baseline is the published
[Multi-tenancy](../docs/capabilities/multi-tenancy.mdx) page: today the SQL tier can route a scope's session to a data
source the application chooses, and nothing else. Why, and what was rejected, is in
[ADR-0160](../docs/decisions/0160-a-store-per-tenant-on-the-sql-tier.md).

## Intent

A developer writes a single-tenant application on the SQL tier, one schema without a tenant column, and runs it with a
store per tenant: each tenant's data in a database or a file of its own, inside one instance. The framework keeps the
tenant catalog, makes a tenant's store in one operation that resumes after a failure, runs the migration plan on the
catalog and on every tenant store, refuses a statement that has no tenant or whose tenant is not ready, lets a job work
across tenants, and suspends, exports and erases one tenant's store. The same application runs as an instance per
tenant with one tenant configured, and nothing in its code changes between the two.

## User scenarios

### Provision a tenant (P1)

An operator adds a customer.

- Given a host on `AddElarionTenantStores(SqliteTenantStores.In(catalog, directory))` whose plan has a tenant stream and required data,
  when `ITenantStores.ProvisionAsync("acme")` runs, then the file `acme.db` exists, holds the tenant stream's tables and
  the required data, the catalog does not hold them, and the tenant is active.
- Given a provisioning that failed in a step of the plan, when `ProvisionAsync("acme")` is called again, then it
  resumes and the tenant becomes active; while it failed, the tenant is provisioning and not served.
- Given the same host on PostgreSQL, when a tenant is provisioned, then a database `{catalog}_acme` exists on the
  catalog's server.
- Given an id that cannot name a file (`Acme`, `../acme`, longer than 40 characters), when it is provisioned, then the
  call is refused.

### Serve a request in its tenant's store (P1)

A request is in tenant `acme`.

- Given two active tenants, when a scope inside `acme` writes through `ISqlSession`, then `acme`'s store has the row and
  the other's does not.
- Given a scope with no tenant, a scope in a system scope, or a scope in a tenant the catalog does not know, when its
  `ISqlSession` runs a statement, then the statement is refused with `TenantStoreUnavailableException` and the reason
  `NoTenant`, `SystemScope` or `UnknownTenant`.
- Given a scope that ran a statement in `acme`, when it enters `globex` and runs another, then it is refused with
  `TenantScopeViolationException`.
- Given any scope, when it asks for `ISqlOwnStoreSession`, then it reads the catalog, and the session is not the scope's
  `ISqlSession`.

### Keep every store on the plan (P1)

A new version of the application adds a step to the tenant stream.

- Given tenants provisioned by an older node, when a node with the newer plan opens a tenant's store, then it is refused
  with the reason `Behind`; after `MigrateAllAsync`, or after the host's runner ran, it is served, and the catalog
  records the new position.
- Given a node still on the older plan, when it opens a store the newer node migrated, then it is served.
- Given a suspended tenant, when the host's runner runs, then its store is not migrated; when it is activated, it is.

### Work across tenants (P2)

A nightly job writes in every tenant's store.

- Given five tenants of which one is suspended, when `ITenantLoop.ForEachTenantAsync` runs with `MaxConcurrency = 2`,
  then the work runs once in each of the four active tenants, in a scope inside each, at most two at a time, and there
  is one result per tenant; the work that threw for one tenant is that tenant's result, and the others completed.

### Suspend, export and erase (P2)

A customer pauses, asks for their data, and leaves.

- Given an active tenant, when it is suspended, then its store is refused with the reason `NotActive` and kept; when it
  is activated, it is served again with its data.
- Given an active tenant, when it is exported, then the stream holds the whole store: a database file on SQLite, a SQL
  script on PostgreSQL.
- Given an active tenant with a login, when it is erased, then its file or database is gone, its catalog row says
  erased and holds no location, name or login, its store is refused, and its id cannot be provisioned again.

### Record which tenants a login may enter (P2)

- Given two tenants, when a login is added to both (one of them twice), then the catalog lists both for the login;
  when one is removed, it lists the other; a login cannot be added to a tenant the catalog does not know.

### Run as an instance per tenant (P1)

- Given the same application on `AddElarionTenantStores(SqliteTenantStores.In(catalog, directory), o => o.Tenant = "acme")`, when its
  plan runs, then the configured database holds the catalog and the tenant's tables, the tenant is active, every scope
  writes there without entering a tenant, the catalog session is the scope's session, and provisioning another tenant
  or erasing this one is refused.

### Compose the host with a store per tenant (P1)

A host composes with the [composition entry](0025-composition-entry.md).

- Given `builder.AddElarion(e => e.UseTenantStores(SqliteTenantStores.In(catalog, directory)))` or
  `e.UseTenantStores(PostgreSqlTenantStores.On(catalog))`, when the host is built, then it is not refused as naming no database, its
  catalog session is the catalog, a scope inside a tenant has that tenant's store as its session, and the referenced
  packages' stores are registered on the store ADR-0160 places them in.
- Given the tenant-store form with a `null` catalog connection string, when the host is built, then it builds; when it
  starts, then it refuses, naming the missing catalog connection string; likewise a missing SQLite directory and a
  missing migration plan.

### Run the framework's background work in every store (P1)

The framework's workers keep the stores that live in each tenant's store
([ADR-0164](../docs/decisions/0164-the-framework-s-background-work-runs-in-every-store.md)).

- Given two active tenants with an outbox message in each, when the outbox's worker runs, then both messages are
  delivered, each consumer runs in a scope inside the tenant whose outbox held the message, and its writes land in that
  tenant's store.
- Given two active tenants with audit records past retention in each, when the audit retention runs, then each store
  keeps only its records within retention; likewise the idempotency keys' purge the host registers, which runs once in
  each tenant.
- Given two active tenants of which one's outbox cannot be read, when the worker runs, then the other's message is
  delivered and the failure is logged with the failing tenant.
- Given three tenants of which one is suspended, when the loop across stores runs, then the work runs once in each of
  the two active tenants, every scope it creates is inside that tenant, and there is one result per tenant.
- Given a host with one database, when its workers run, then there is no loop across stores and each runs its work
  once on the application's scopes, as before; likewise an instance for one tenant.

### Serve many tenants through a pooler (P2)

Added on 2026-12-28 ([ADR-0320](../docs/decisions/0320-only-the-connections-that-serve-a-tenant-go-through-a-pooler.md)): a
pooler in transaction mode lets the nodes share the connections to a tenant's database, and keeps nothing that belongs to a
session.

- Given a host that names a pooler, when a tenant is provisioned, migrated, suspended, activated and erased, then no
  connection goes through the pooler.
- Given the same host, when a scope inside the tenant reads and writes, then its connections go through the pooler and
  reach the tenant's database only.
- Given a host that names a pooler, when it also runs as one module or enforces tenant rows, then it refuses to start and
  names both settings; an instance for one tenant, which does not use the pooler, starts.
- Given the pooler's settings without a host name, when the host is built, then it is refused.

## Requirements

- **FR-001**: The SQL tier MUST keep a tenant catalog on the configured database that records each tenant's id, state
  (provisioning, active, suspended, erased), store location and the position of its store in the plan, and which
  tenants a login may enter.
- **FR-002**: Provisioning MUST create the tenant's store, run the tenant's steps of the plan on it including required
  data, and mark the tenant active, and calling it again after a failure MUST resume it.
- **FR-003**: A migration stream MUST belong to either the catalog's or the tenant's set of steps; the host's plan
  MUST run the catalog's set on the catalog and then the tenant's set on every active tenant's store, with bounded
  concurrency, and record each tenant's position.
- **FR-004**: The scope's `ISqlSession` MUST refuse a statement when the scope has no tenant, is a system scope, or its
  tenant is unknown, not active, or behind the node's plan; it MUST NOT fall back to another database. A command in no
  tenant or in the system scope MUST run when it needs no tenant's store: its unit of work holds no transaction, a statement
  of the session stays refused until the command has ended, also in a tenant it enters, and a preview is refused.
- **FR-005**: The catalog session and the tenant's session MUST be distinct types to the compiler, neither assignable
  to the other, and the generated statements MUST run on both.
- **FR-006**: The framework MUST ship a loop across the active tenants with bounded concurrency that gives each tenant
  a scope inside it and one result.
- **FR-007**: Suspending, activating, exporting and erasing a tenant MUST each be one operation; erasure MUST drop the
  store and keep the tenant's catalog row without its location, name and logins, and an erased id MUST NOT be
  provisioned again.
- **FR-008**: Each framework store MUST declare whether it lives in the catalog or in the tenant's store.
- **FR-009**: A node SHOULD open a tenant's connections on first use and close them when idle.
- **FR-010**: The same application MUST run as an instance per tenant when one tenant is configured, without code
  changes.
- **FR-011**: A scope that used one tenant's store MUST refuse a statement in another tenant.
- **FR-012**: The composition entry MUST name a store per tenant as the host's database, MUST NOT register a package
  default's store on a database ADR-0160 does not place it in, and MUST refuse to start without the catalog's
  connection string, the SQLite directory or the migration plan.
- **FR-013**: Under a store per tenant, every framework background worker whose store lives in the tenant store (the
  outbox's delivery and retention, the idempotency keys' purge, the audit trail's retention, the blob and staged-upload
  sweeps, the settings' re-protection) MUST do its work in every tenant store the node serves, with bounded concurrency
  and in scopes inside the tenant, through one seam the workers share.
- **FR-014**: A failure of the background work in one tenant store MUST NOT stop the work in the others, and MUST be
  logged with the tenant.
- **FR-015**: The outbox's delivery MUST deliver each message in a scope inside the tenant whose store holds it.
- **FR-016**: On a host with one database, and on an instance for one tenant, the background workers MUST behave as
  before, without a loop across stores.
- **FR-017**: On PostgreSQL a host MUST be able to name a pooler for the connections that serve a tenant, and every other
  connection MUST go to the server: the catalog's, those of migrations and of the database commands, and those that
  create, export and drop a store.
- **FR-018**: A host that names a pooler MUST refuse to start when it also gives its sessions a module's role or a tenant.
- **FR-019**: A connection through the pooler MUST NOT prepare statements by itself unless the pooler's settings ask for it.

## Success criteria

- **SC-001**: An application written for one tenant gains a store per tenant by changing its registration call only.
- **SC-002**: No statement of a scope without an active, current tenant reaches any tenant's data.
- **SC-003**: A provisioning interrupted at any point completes when it is started again.
- **SC-004**: Exporting or erasing one tenant touches no other tenant's data.

## Out of scope

- A store per tenant on the EF tier; it keeps its filter.
- Rows per tenant on the SQL tier (PostgreSQL row-level security stays a recipe).
- Actor snapshots under a store per tenant (an actor has no tenant), settings change notification across nodes in a
  tenant's store and the in-memory integration bus's tenant; listed in ADR-0164. (The Web Push VAPID key pair, listed
  there too, is now in the catalog; actor snapshots in the catalog, settings change notification from a tenant's
  store and the in-memory bus's tenant are built by [spec 0037](0037-tenant-store-gaps.md).)
- A test fixture for a store per tenant, per-tenant database commands, and stores on more than one server; listed in
  ADR-0160. (The test fixture and the per-tenant database commands are built by [spec 0037](0037-tenant-store-gaps.md);
  stores on more than one server stay out of scope.)

## Decisions

- [ADR-0160](../docs/decisions/0160-a-store-per-tenant-on-the-sql-tier.md): a store per tenant on the SQL tier.
- [ADR-0164](../docs/decisions/0164-the-framework-s-background-work-runs-in-every-store.md): the framework's background
  work runs in every store.
