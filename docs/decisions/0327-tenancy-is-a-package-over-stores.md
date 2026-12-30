---
type: Architecture Decision Record
title: "ADR-0327: Tenancy is a package over stores, and no table is shared between tenants"
description: "A tenant inside one application is a store of its own: a database on PostgreSQL, a file on SQLite. Core knows stores and never tenants; the opt-in package Elarion.Tenancy says which store a scope works on. Tenant columns, row-level security, [SqlTenantScoped] and the tenant filter of the EF Core adapter go, without a replacement in the framework."
status: stable
---
# ADR-0327: Tenancy is a package over stores, and no table is shared between tenants

- Status: Accepted (implemented 2026-12-30)
- Date: 2026-12-30
- Supersedes: [ADR-0075](0075-ambient-tenant-scoping.md), [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md),
  [ADR-0191](0191-the-current-tenants-rows-are-generated-statements.md),
  [ADR-0321](0321-tenant-rows-need-a-session-of-their-own.md),
  [ADR-0326](0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md)
- Amends: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the store per tenant is the only form, has left core, and has the
  devices), [ADR-0224](0224-tenancy-builds-on-jobs.md) (no label on a row),
  [ADR-0240](0240-a-client-event-topic-can-be-cut-per-tenant.md) (a topic is cut by the store),
  [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (tenant scoping leaves the list),
  [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (tenant stores are a battery, not core),
  [ADR-0318](0318-the-audit-trail-names-the-tenant-and-has-a-reader.md) (who reads which trail; a record and its seal name no tenant),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) and
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (their code is in the package, and the commands name a store)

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
2. **Core knows stores and never tenants.** Its seams are in `Elarion.Abstractions.Stores`, and without the package each is the one
   database at no cost:
   - which database the session of a scope opens (`ISqlDatabase`);
   - the application's own store, which belongs to no tenant (`ISqlOwnStoreDatabase`, `ISqlOwnStoreSession`, `MigrationStore.Own`). Role
     leases, app passwords, the key ring, the VAPID keys, client calls, the software releases of devices and jobs across tenants
     (`[OwnStore]`) are kept there. "Catalog" is the package's word for its list of tenants;
   - running background work once in every store (`IStoreLoop`);
   - finding the store of a thing that arrives with nothing but a name, such as a device that signs in (`IStoreIndex`). A webhook
     needs none: its source answers whose it is;
   - which store a scope is in, for what is shared outside a store: cached results, the audience of a live update, locks in memory
     (`IScopeStore`, read with `StoreScope.In`). The answer has four forms and not one empty key: one store only, the application's own, the
     store with this key, and *none*. What asks in *none* shares nothing, because a common "no tenant" entry can be filled by one
     tenant and read by another. The key is the same on every node, since hints carry it from one to the other, and it is in no table.
     An application can answer this seam itself, which is what point 5 needs.
3. **`Elarion.Tenancy` is a battery of its own.** It has the catalog of tenants, what resolves the tenant of a request, creating,
   migrating, suspending, exporting and erasing a store, work for every tenant, and the module and page to operate it. It references `Elarion`
   and `Elarion.Sql`, and no database package references it. A database package gives a `TenantStoreSource`, which is all it knows of
   tenants, and the host hands it over: `UseTenantStores(PostgreSqlTenantStores.On(connectionString))`. An application that does not
   reference the package has no tenant in its tables and settings. `ResourceFilterAttribute.TenantProperty` and
   `FeatureEvaluationContext.TenantId` stay, because they describe a claim or a fact and no store.
4. **The door is per operation, not one for all requests.**
   - *Where the tenant comes from.* The accounts are in the tenants' stores, so the request says which one it is for, before anybody is
     signed in: a host name, a route or a header (`Elarion.Tenancy.AspNetCore`, a package of its own because it needs ASP.NET Core). Otherwise
     it is the caller's claim. An unknown tenant is a 404, a suspended one a 503.
   - *A sign-in is bound to its tenant.* The same user id can be two people in two stores, so the ticket carries the tenant, in its properties
     and not only in the principal, which ASP.NET Core Identity makes anew every half hour.
   - *Refusal.* An operation that works in a store and has none is refused with the module's code `*.store_required`. Sign-in, pairing, the
     receipt of a webhook and public pages are asked nothing. The same holds for connections, MCP, gRPC and WebDAV.
   - *The people who run the application* hold `TenancyPermissions.WholeApplication`. It says where they work and allows no operation by itself.
     It is held by name: `GrantAll` does not include it, it is in no permission set, and nobody whose principal names a tenant holds it. So
     neither an administrator of a tenant nor a sign-in that lost its claim works for all. Jobs, queues, journals and the audit trail have tables
     in the application's own store; for mail, webhooks, workflows and settings the operator names a tenant with the request.
5. **The tenant filter of the EF Core adapter went and is not replaced.** It was released in 0.5.2 (`ITenantScoped`,
   `AddElarionTenantScopingEntityFrameworkCore`). An application that uses it has three ways, and the changelog says them:
   - keep its shared tables, with a query filter and a stamp of its own on its `DbContext`, **and** its own answer to the last seam of
     point 2. 0.5.2 also kept the results of `[Cacheable]` apart per tenant; with the filter alone, one tenant is served another's result;
   - move each tenant to a store of its own, on the SQL session;
   - run one instance per tenant.
   The package supports the SQL session only.
6. **The fixed tenant of an instance (`TenantStoreOptions.Tenant`) went.** An instance for one tenant is an application without
   tenants, or, where the same build serves both, a host with one tenant provisioned.
7. **SQLite is backed up as one archive.** `backup create` and `ISqliteBackup` copy the application's file and each tenant's with SQLite's own
   backup while they are written to, into one tar with a list of the tenants. Each file is consistent in itself. They are copied one after the
   other and the application's goes last, so every store in the archive is known to its catalog; where a tenant was added meanwhile, the copy goes
   on until the list is the same twice. `backup restore` takes all of it or one tenant, with the application stopped, and keeps the files
   it replaces. The catalog names a tenant's file and not its path, so an archive can be restored in another directory. The command is in
   `Elarion.Sql.Sqlite` and serves an application without tenants the same way. PostgreSQL has its own tools.
8. **The columns go by a migration that looks first.** A table that holds the rows of more than one tenant stops the plan before that
   table changes; tables whose step ran before it stay migrated. One with the rows of a single tenant, which is a tenant's store of a preview, loses the column. No release had these columns
   but previews did, so this protects those. A host cannot have a tenant context without stores any more, so there is no start check for it.
9. **The audit trail names no tenant either.** The store a record is in says whose it is. One record would lose something: that of a
   call refused in an unknown or suspended tenant, which is in the application's own store. It has the tenant's name as the detail
   `tenant`, and the migration puts the name of earlier ones there. A seal is made of `elarion.audit.seal/v1` again, without a tenant, and
   the second layout of ADR-0318 is gone with its count of records whose tenant no seal covers. No release could seal; builds of `main`
   made seals of the second layout for a day, and those no longer verify. Rejected: keeping the column, which every application would carry
   for good for seals that hardly anybody has; reading the second layout with an empty tenant, which is code for the same few seals; and
   sealing those records anew in the migration, which would sign what nobody checked.
10. **Devices are in their tenant's store,** so a pairing, a configuration or a command commits with the tenant's data. The index of
    point 2 knows the store of a device id and of a pairing code. The id is unique in the whole application. Releases of software are the
    application's, and a rollout is counted and driven per store. The device of a suspended tenant is told to come back later (503); that of an
    erased one is refused, and an open connection ends.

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

The trial left open how rollouts, suspended tenants and open connections behave; point 10 has the answers. A step of the migration plan runs in
one store, so it cannot move the devices of a preview from the catalog into the stores. The changelog has the statements.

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
- An identity that is not a sign-in of the application (a token of an identity provider, an app password) needs the tenant's claim in its
  principal.
- Entries of a journal that a preview wrote in a tenant's store have keys that named the tenant. After the upgrade they are not found by key.
- The rule in `AGENTS.md` to test each feature with rows per tenant and with a store per tenant becomes: test it with two stores.

## Rejected alternatives

- **`GrantAll` includes the permission for the whole application.** The administrator role of a tenant usually has `GrantAll`. One of its people whose
  sign-in lost its tenant would then operate all of them.
- **A permission per operator module**, as ADR-0326 had it. Where somebody works is one question, and six answers to it can differ.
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
