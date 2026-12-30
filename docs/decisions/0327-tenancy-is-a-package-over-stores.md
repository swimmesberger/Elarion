---
type: Architecture Decision Record
title: "ADR-0327: Tenancy is a package over stores, and no table is shared between tenants"
description: "A tenant inside one application is a store of its own: a database on PostgreSQL, a file on SQLite. Core knows stores and never tenants; the opt-in package Elarion.Tenancy says which store a scope works on. Tenant columns, row-level security, [SqlTenantScoped] and the tenant filter of the EF Core adapter go, without a replacement in the framework."
status: draft
---
# ADR-0327: Tenancy is a package over stores, and no table is shared between tenants

- Status: Proposed (step 1 of the order of work is built: the package `Elarion.Tenancy`; a trial with devices is described below)
- Date: 2026-12-30
- Would supersede: [ADR-0075](0075-ambient-tenant-scoping.md), [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md),
  [ADR-0191](0191-the-current-tenants-rows-are-generated-statements.md),
  [ADR-0321](0321-tenant-rows-need-a-session-of-their-own.md),
  [ADR-0326](0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md)
- Would amend: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the store per tenant becomes the only form, and leaves core),
  [ADR-0224](0224-tenancy-builds-on-jobs.md) (no label on a row),
  [ADR-0240](0240-a-client-event-topic-can-be-cut-per-tenant.md) (a topic is cut by the store),
  [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (tenant scoping leaves the list),
  [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (tenant stores are a battery, not core; built),
  [ADR-0318](0318-the-audit-trail-names-the-tenant-and-has-a-reader.md) (what the application's own trail keeps, point 9),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) and
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (their code is in the package)

## Context

Most applications have no tenants in them. They run one instance per customer, and whatever runs those instances knows the
customers. An application that serves several tenants from one process is the exception: a prototype, or a small product with 10 to
50 tenants, perhaps 100 later.

The framework supports the exception in two ways. A tenant can have a store of its own (ADR-0160), or tenants share the tables and
each row names its tenant (ADR-0075, ADR-0190). Shared tables are the way that everybody pays for:

- 15 batteries name a tenant in about 980 lines of code. 11 of them have a `tenant_id` in their tables, which is null, or empty where the
  key needs a value, almost everywhere.
- A unique key that includes it has to treat null as a value. That is a rule in `AGENTS.md` because it was got wrong.
- "No tenant" means four things: an application without tenants, a sign-in that names none or two, work of the whole application,
  and the person who runs all of it. The code cannot tell them apart, so each operator module asks for a permission more (ADR-0326).
- A query that forgets the tenant shows another customer's rows. The generated predicate, the policy in the database and the
  refusal of poolers (ADR-0321) exist to catch that.

A default tenant that is always there would remove the null, and keep the column, the predicate and the four meanings.

## Decision

1. **A tenant is a store:** a database on PostgreSQL, a file on SQLite. No table holds the rows of two tenants, and no table of the
   framework names a tenant, except the catalog of the package below and the
   record of point 9.
2. **Core knows stores and never tenants.** It has these seams, and without the package each is the one database at no cost:
   - which database the session of a scope opens (`ISqlDatabase`, which exists);
   - the application's own store, which belongs to no tenant (`ISqlCatalogDatabase`, `ISqlCatalogSession`, `MigrationStore.Catalog` and
     `IStoreLoop.OwnStore`, which exist; "catalog" is the package's word, so they get a neutral name). Role leases, app passwords, the key
     ring, the VAPID keys, client calls and jobs across tenants are kept there;
   - running background work once in every store (`IStoreLoop`, which exists);
   - finding the store of a thing that arrives with nothing but a name, such as a device that signs in (`IStoreIndex`, new). A webhook
     needs none: its source answers whose it is;
   - which store a scope is in, for what is shared outside a store: cached results, the audience of a live update, locks in memory (new).
     The answer has four forms and not one empty key: one store only, the application's own, the store with this key, and *none yet*.
     What asks in *none yet* shares nothing, as the handler cache does today, because a common "no tenant" entry can be filled by one
     tenant and read by another. The key is the same on every node, since hints carry it from one to the other, and it is in no table.
     An application can answer this seam itself, which is what point 5 needs.
3. **`Elarion.Tenancy` is a battery of its own.** It has the catalog of tenants, what resolves the tenant of a request, creating,
   migrating, suspending, exporting and erasing a store, work for every tenant, and the page to operate it. It references `Elarion` and
   `Elarion.Sql`, and no database package references it. A database package gives a `TenantStoreSource`, which is all it knows of
   tenants, and the host hands it over: `UseTenantStores(PostgreSqlTenantStores.On(connectionString))`. An application that does not
   reference the package has no tenant in its tables and settings. Of the contracts that name one today, `ClientCommandOptions.TenantId`,
   `[AcrossTenants]` and the operator permissions go to the package or get the neutral word; `ResourceFilterAttribute.TenantProperty`,
   `AuditRecord.TenantId` and `FeatureEvaluationContext.TenantId` stay, because they describe a claim or a fact and no store.
4. **The door is per operation, not one for all requests.** The tenant is resolved before the caller is authenticated where the request
   says it (a host name, a route), since the accounts are in the tenant's store, and from the caller's claim otherwise. An operation that
   works in a tenant's store and has none is refused, which the session does today. Sign-in, pairing, the receipt of a webhook and public
   pages are asked nothing. The same holds for connections, MCP, gRPC and WebDAV. A person who runs the whole application gets the
   application's own store with one permission of the package, which `GrantAll` does not include. Jobs, queues, journals and the audit
   trail have tables there; for mail, webhooks, workflows and settings the operator picks a tenant. The permissions of ADR-0326 stay until
   this is built.
5. **The tenant filter of the EF Core adapter goes and is not replaced.** It was released in 0.5.2 (`ITenantScoped`,
   `AddElarionTenantScopingEntityFrameworkCore`). An application that uses it has three ways:
   - keep its shared tables, with a query filter and a stamp of its own on its `DbContext`, **and** its own answer to the last seam of
     point 2. 0.5.2 also kept the results of `[Cacheable]` apart per tenant; with the filter alone, one tenant is served another's result;
   - move each tenant to a store of its own, on the SQL session;
   - run one instance per tenant.
   The package supports the SQL session only. The filter goes in the release that has the package, not before it, and the changelog says
   the three ways.
6. **The fixed tenant of an instance (`TenantStoreOptions.Tenant`) goes.** An instance for one tenant is an application without
   tenants, or, where the same build serves both, a host with one tenant provisioned.
7. **SQLite is backed up as one archive.** The application's file and each tenant's file are copied with SQLite's own backup while they are
   written to, and packed into one archive with a list of the tenants. Restoring takes the whole archive or one tenant.
   Each file is consistent in itself, and they are copied one after the other: the application's file goes last, so that every store in the
   archive is known to its catalog.
8. **No column goes while tenants can share its table.** Each battery that loses its column refuses to start in a host that has a tenant
   context and no store per tenant, and the migration that drops the column refuses while a row names a tenant.
9. **The audit trail of the application's own store keeps the tenant's name.** A refused call to an unknown or suspended tenant has no other
   place to be recorded, and the seals cover the name. It is a fact in a record, not what separates rows. A tenant's own trail needs none.

## What was tried

Both on 2026-12-30, on one machine, with the framework as it is on `main`.

**100 tenants**, each with the tables of jobs, queues, journals, mail, settings and workflows, and 40 tables of the application:

| | PostgreSQL 16 | SQLite |
| --- | --- | --- |
| Creating 100 stores | 11.6 s | 1.75 s |
| Restart, nothing to migrate | 0.62 s | 0.31 s |
| Restart, one new step in every store | 0.73 s | 0.62 s |
| One idle node | 119 connections, 55 transactions/s | |
| Three idle nodes | 479 connections, 1,021 transactions/s | |
| Smallest store | 10 MB | |
| Archive of all files (542 MB) under load | | 5.85 s, all 100 intact after the restore |

Three nodes need more than the 100 connections PostgreSQL allows by default: raise the limit or put a pooler in front (ADR-0320).

**Devices without a tenant column.** Devices are the hardest battery, because a device signs in before anybody knows its tenant, and
ADR-0160 kept them in the catalog for it. The trial moved them into the store of the tenant and dropped the column:

- A sign-in and a pairing code find their store through `IStoreIndex`. The id of a device stays unique in the whole application.
- The mark that a device is offline, its history and its event are one transaction. They were two, in two databases, with a rule for a crash
  in between. A pairing is now undone with the handler that failed.
- The lines that name a tenant in the two device packages went from 163 to 67. The code did not get smaller by itself: what went came
  back as the index and the grouping of devices by store.
- 657 of the 680 device tests passed before their expectations were brought up to date. 22 of the 23 others put tenants on one database,
  which is what this decision ends, and one lists the migrations.

It left these open, and they are part of the work:

- **Rollouts of firmware.** `Elarion.Devices.Updates` joins the releases, which are the application's, with the devices in one statement. The
  releases stay in the application's store, and a rollout has to be counted and driven per tenant store.
- **A suspended tenant.** Its devices were let in and told to come back later. The sign-in now fails while it opens the store, and
  has to say "come back later" instead of "wrong token", or a device drops its token.
- **An open connection.** The trial keeps the connection of a device whose store does not answer, and a suspended or erased tenant looks the
  same. Refused has to end the connection; only unreachable may keep it.
- **Moving existing devices** from the catalog into the stores. A step of the migration plan runs in one store and cannot do it.
- **Names in the index** of an erased tenant, and of a device whose creation was rolled back.

## Consequences

- An application without tenants loses every trace of them: columns, null rules, permissions, settings.
- Isolation no longer depends on a predicate. A query that forgets the tenant has only one tenant's rows to find.
- One customer can be exported, restored, moved or deleted without touching another one.
- There is no query across tenants. A report over all of them runs per store and adds up, or reads a table that a job fills.
- There is no transaction across two tenants, or across a tenant and the application's own store.
- Each store costs connections, idle work and 10 MB on PostgreSQL. This is right for up to about a hundred tenants, and wrong for an
  application that anybody signs up for by the thousand. Such an application keeps its rows apart itself.
- **It breaks applications with shared tables.** The changelog names what to write instead. Nothing converts the tables: a tenant's rows are
  copied into its store with a command the application writes.
- The rule in `AGENTS.md` to test each feature with rows per tenant and with a store per tenant becomes: test it with two stores.

## Order of work

`main` publishes a preview with every merge, so each step leaves it safe for a host with tenants.

1. **The package** `Elarion.Tenancy` with what `Elarion.Sql` had, without a change of behavior. Built.
2. The seam that says which store a scope is in, with its four answers, for the cache, client events, client commands and the workers.
3. The archive for SQLite. It depends on no other step.
4. The door and the application's own store (point 4). Then the permissions of ADR-0326 go.
5. The end of shared tables: `[SqlTenantScoped]`, row-level security, the filter of EF Core, and the refusal of point 8. This is the release
   that breaks applications, and it needs this record accepted.
6. The columns, a few batteries at a time, jobs, queues and journals first.
7. Devices and their updates last, with the open points above. They are the hardest, and nothing waits for them.

## Rejected alternatives

- **Columns first, shared tables last.** The order this record had before its review. In between, a host with shared tables starts and shows
  each tenant the rows of all in every battery that has lost its column.
- **One empty key for every scope without a store.** Also from before the review; see point 2.
- **`UseTenantStores()` after `UsePostgreSql(…)`.** The database would be named first as the application's and turned into the catalog by a
  later call, and what a package registered in between would be on the wrong store.
- **A default tenant in every application.** It gives applications without tenants a tenant to configure, to resolve and to see in their tables.
- **Keep shared tables as an option.** Every battery then keeps the column, the null rule and both sets of tests, which is the cost this
  removes.
- **A schema per tenant on PostgreSQL.** It isolates as well as a database, and an application whose tables name no schema would need no
  statement rewritten: a data source per tenant with its own `Search Path` does it. It is not the form to start with. The schemas of modules
  have fixed names (`billing.invoices`), in generated and in hand-written SQL, and module roles rest on them, so it would work for applications
  without them only. It saves no connections, because each tenant still has a pool, and a tenant could no longer be moved to another server
  or dumped and dropped as one thing. It can come later as another `TenantStoreSource`, without a change to what this record decides.
- **A prefix on each table, for one SQLite file.** The same idea where there are no schemas, but there is no search path either: every
  statement, index and migration would be rewritten when it runs, also in the SQL an application writes by hand. The generated statements are
  fixed when the application is built.
- **One SQLite file with a tenant column.** One file is the easiest to back up, and it brings back shared tables for the database that has no
  row-level security. The archive gives the one file where it is needed, at the backup.
- **Devices stay in the application's store, with the key of the store in a column.** The smaller change. It keeps a tenant column
  under another name, and the two transactions.
- **`IStoreLoop` for a sign-in.** It would ask every store for the device, so 100 statements for each sign-in. It cannot answer where a name is
  without asking everywhere.
