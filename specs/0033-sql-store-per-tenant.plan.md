---
type: Plan
title: "Plan 0033: a store per tenant on the SQL tier"
description: "How spec 0033 is built: the session split in Elarion.Sql, the step sets and the position in Elarion.Migrations, the new Elarion.Sql.Tenancy package (catalog, directory, pools, router, lifecycle, loop), the provider halves for PostgreSQL and SQLite, the framework stores moved to the catalog, and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T22:00:00Z }
status: stable
---
# Plan 0033: a store per tenant on the SQL tier

How [spec 0033](0033-sql-store-per-tenant.md) is built. The decision and its rejected alternatives are in
[ADR-0160](../docs/decisions/0160-a-store-per-tenant-on-the-sql-tier.md). Built on 2026-12-07 in three commits: the
session split, the step sets, and the package with its providers.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `ISqlStatementSession` (the statement surface), `ISqlSession` and `ISqlCatalogSession` derive from it; `ISqlCatalogDatabase` with `OpenSessionAsync` and `BeginTransactionAsync`; `AddElarionSqlCatalogDatabase(factory)` keeps the catalog apart; `SqlSession` refuses a database that changes within a scope; statement extensions and the key statements the generator writes take `ISqlStatementSession` (FR-005) |
| `src/Elarion.Sql.Generators` | the key and archive statements' receiver is `ISqlStatementSession` |
| `src/Elarion.Migrations` | `MigrationStream.Store` and `MigrationStore`; `MigrationRunner` runs one set or both; `MigrationRunnerFactory`; `ITenantStoreMigrator`, which turns the host's runner into the catalog's runner followed by the tenant stores; `MigrationPosition`; `OneDatabaseRegistration`, applied by `db snapshot` and `db dump` to their throwaway database (FR-003) |
| `src/Elarion.Sql.Tenancy` (new) | `TenantInfo`, `TenantState`, `TenantIds`, `TenantStoreUnavailableException`, `TenantStoreRefusal`, `ITenantCatalog`, `ITenantStores`, `ITenantLoop`, `TenantStoreOptions`, `ITenantStoreProvider`, `AddElarionTenantStores`; internally the catalog's stream and tables, `SqlTenantCatalog` on generated records, `TenantDirectory` (the node's copy), `TenantDataSources` (pools with leases), `TenantStoreDatabase` (the scoped router), `TenantScopedServices` (scopes inside a tenant), `TenantStores` (lifecycle and the migrator), `TenantLoop` |
| `src/Elarion.Sql.PostgreSql` | `AddElarionPostgreSqlTenantStores`, `PostgreSqlTenantStoreOptions`, the provider half: `CREATE DATABASE`, `DROP DATABASE … WITH (FORCE)`, `pg_dump` with the connection in `PG*` variables |
| `src/Elarion.Sql.Sqlite` | `AddElarionSqliteTenantStores`, the provider half: a file per tenant, `VACUUM INTO` for the export |
| `src/Elarion.Scheduling.PostgreSql`, `Coordination.PostgreSql`, `AppPasswords.PostgreSql`, `Devices.PostgreSql` | their streams are the catalog's, and they open sessions on `ISqlCatalogDatabase` (the purge on `ISqlCatalogSession`) (FR-008) |

## The scope's database

`TenantStoreDatabase` is the scoped `ISqlDatabase`. `SqlSession` asks it for the data source on every statement, so the
router sees each change of the scope's tenant. Order of checks: a maintained tenant (`TenantStoreAccess`, entered only by
the migrator and provisioning) is pinned without the gate; a system scope, then a missing tenant are refused; a tenant
the scope already pinned is returned; else the directory entry is read and its state and position checked, and a lease
is taken from `TenantDataSources`. A pinned scope asked for another tenant throws `TenantScopeViolationException`. The
lease ends when the scope is disposed.

`TenantPlan` computes the required position once, from `MigrationRunnerFactory.Create(noDatabase, Tenant).DescribePlan()`;
describing the plan reads no database.

## The plan per store

`TenantStores.MigrateStoreAsync(tenant, location)` makes a data source for the location (or takes the configured
database's migration factory on an instance for one tenant), builds a runner of the tenant's set with
`TenantScopedServices` as the step provider, runs it, and merges `MigrationPosition.Of(plan)` into the catalog row. The
host's runner reaches it through `ITenantStoreMigrator`; `MigrateAllAsync` and the migrator share one parallel loop.

## The composition entry

Added after the three commits (FR-012). `UsePostgreSqlTenantStores` and `UseSqliteTenantStores` sit beside
`UsePostgreSql` and `UseSqlite` and share `TenantStoreComposition.UseTenantCatalog` in `Elarion.Sql.Tenancy`, which names
the database and adds the start check for the migration plan. The named database keeps its kind and carries
`ElarionDatabase.IsTenantCatalog`: a flag rather than a kind of its own, because the kind says which database's SQL a
default writes, and the PostgreSQL defaults go on registering on PostgreSQL under a store per tenant. The defaults that
run on the SQL session (outbox, idempotency, audit trail, actor snapshots) need no change: the session is the tenant's
store. The one default that opened the configured connection string itself, the handler cache's PostgreSQL second
level, skips the catalog. A missing catalog or directory registers throwing factories so that the host builds, and the
start check names it: the catalog through `ElarionStartCheck`, the directory through a check of the SQLite call.

## The background work

Added after the composition entry (FR-013 to FR-016,
[ADR-0164](../docs/decisions/0164-the-framework-s-background-work-runs-in-every-store.md)).

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `IStoreLoop` (`ForEachStoreAsync(work, ct)`, the work given a scope factory) in `MultiTenancy`; `TenantRunResult` moves here from `Elarion.Sql.Tenancy` so that both loops share it |
| `src/Shared/StoreLoop` | `EveryStore.RunAsync`: without a loop the work runs once with the application's scope factory and its exception reaches the worker; with one each tenant's failure is logged with the tenant. Compiled into each worker package |
| `src/Elarion.Sql.Tenancy` | `TenantStoreLoop`, registered when `Tenant` is unset: the served tenants of `TenantDirectory.List()` (active, position covering `TenantPlan.Required`), `BackgroundConcurrency` at a time, each handed `TenantScopedServices`; `TenantLoop.RunAsync` is the one loop the loop across tenants, the loop across stores and the migration plan share; `OneDatabaseRegistration` removes the loop |
| `src/Elarion.Messaging.Outbox` | `OutboxDeliveryService` takes `IStoreLoop?`; a cycle runs `DrainAsync` (claim until a batch comes back short) through it and delivers on the store's scope factory, so the consumer's scope is inside the tenant; the retention purge likewise |
| `src/Elarion.Idempotency.PostgreSql`, `src/Elarion.Auditing.PostgreSql` | the purge and the retention take `IStoreLoop?` and run through it |
| `src/Elarion.Blobs`, `src/Elarion.Settings.DataProtection` | the two garbage collectors (each store drained) and the start-time re-protection take `IStoreLoop?` |

The workers take the loop as an optional constructor parameter, which the container leaves `null` when nothing registers
it: a host with one database pays a null check per cycle.

## The pooler

Added on 2026-12-28 (FR-017 to FR-019,
[ADR-0320](../docs/decisions/0320-only-the-connections-that-serve-a-tenant-go-through-a-pooler.md)).

| Project | Change |
|---|---|
| `src/Elarion.Sql.Tenancy` | `ITenantStoreProvider.CreateDirectDataSource(location)`; `TenantStores` opens it for a store's migration and for the target of the database commands. `TenantDataSources` keeps `CreateDataSource` |
| `src/Elarion.Sql.PostgreSql` | `PostgreSqlTenantStoreOptions.PoolerConnectionString`, applied over the catalog's string in `CreateDataSource` only; `CreateDirectDataSource` builds from the catalog's string as the login, so `CreateMigrationDatabase` always borrows the data source it is given and the case for `RunAs` is gone; `PoolerGap` is a start check of `UsePostgreSqlTenantStores` |
| `src/Elarion.Sql.Sqlite` | `CreateDirectDataSource` is `CreateDataSource` |

A host that calls `AddElarionPostgreSqlTenantStores` without the composition entry has no start checks, so FR-018 holds
for the composition entry only, as every start check does.

## Tests

| Spec scenario | Test |
|---|---|
| Provision a tenant | `SqliteTenantStoreTests.ProvisioningCreatesTheStoreRunsTheTenantsStepsAndMarksTheTenantActive`, `AProvisioningThatFailedHalfWayResumesWhenCalledAgain`, `AnIdThatCannotNameAFileIsRefused`; `PostgreSqlTenantStoreTests.ATenantsStoreIsADatabaseOfItsOwnFromProvisioningToErasure` |
| Serve a request in its tenant's store | `AScopeWorksOnItsTenantsStoreOnly`, `WithoutATenantTheSqlSessionHasNoDatabase`, `AScopeStaysWithTheTenantItFirstUsed`, `TheCatalogSessionIsTheCatalogInAnyScope`; `SqlCatalogSessionTests` (the types) |
| Keep every store on the plan | `AStoreBehindTheNodesPlanIsRefusedUntilThePlanRanOnIt`, `TheHostsPlanRunsTheCatalogAndThenEveryActiveTenantsStore`; `PostgreSqlTenantStoreTests.ANewerNodeMigratesEveryTenantDatabaseAfterTheCatalog`; `MigrationStoreSetTests` |
| Work across tenants | `TheLoopEntersEveryActiveTenantAFewAtATimeWithAResultEach` |
| Suspend, export and erase | `ASuspendedTenantIsRefusedUntilItIsActivated`, `AnExportIsTheWholeStoreAsADatabaseFile`, `ErasingDeletesTheFileAndKeepsOnlyTheTenantsIdAndDates`; the PostgreSQL export and drop in `ATenantsStoreIsADatabaseOfItsOwnFromProvisioningToErasure` |
| Record which tenants a login may enter | `TheCatalogRecordsWhichTenantsALoginMayEnter` |
| Run as an instance per tenant | `AnInstanceForOneTenantRunsTheSameApplicationOnOneDatabase`, `OnOneDatabaseTheWholePlanRunsOnTheCatalog` |
| FR-008, FR-009 | `TenantStoreUnitTests` |
| Run the framework's background work in every store (FR-013 to FR-016) | `TenantBackgroundWorkTests`: `TheLoopAcrossStoresVisitsEveryTenantThisNodeServesWithScopesInsideIt`, `TheOutboxDeliversEachTenantsMessagesInsideThatTenant`, `ATenantWhoseOutboxFailsDoesNotStopTheOthers`, `TheAuditRetentionPurgeRunsInEveryTenantsStore`, `TheIdempotencyPurgeTheHostRegistersRunsInEveryTenantsStore`, `AHostWithOneDatabaseHasNoLoopAndRunsItsWorkOnceOnItsOwnScopes`, `AnInstanceForOneTenantHasNoLoop`; the existing outbox worker tests (`OutboxDeliveryServiceTests`) for the host with one database. The outbox's own store claims with PostgreSQL's `FOR UPDATE SKIP LOCKED`, so the SQLite tests run the worker over an outbox of the test's own on the session |
| Compose the host with a store per tenant (FR-012) | `TenantStoreCompositionTests`: `UseSqliteTenantStores_ComposesAHost_…`, `UsePostgreSqlTenantStores_ComposesAHost_…`, `ThePackageDefaults_PutEachStoreOnTheDatabaseItBelongsTo`, and the refusals without the catalog, the directory or the migration plan |
| Serve many tenants through a pooler (FR-017 to FR-019) | `PostgreSqlTenantPoolerTests`: `WithAPooler_OnlyTheConnectionsThatServeATenantGoThroughIt`, `ThePoolersConnectionString_DecidesEverySettingButTheDatabase`, `WithoutAPooler_EveryConnectionGoesToTheServer`, `ConfigureDataSource_RunsForEveryDataSource_AfterThePoolerIsNamed`, `APoolerWithoutAHost_IsRefusedAtRegistration`, `APoolerBesideAHostThatRunsAsAModule_StopsTheHost`, `APoolerBesideEnforcedTenantRows_StopsTheHost`; on a server, `PostgreSqlTenantPoolerIntegrationTests.ATenantIsServedThroughThePooler_AndProvisionedMigratedActivatedAndErasedPastIt` |

The PostgreSQL tests run on the shared Testcontainers server and export with the `pg_dump` on the machine's path.

## A package of its own again (2026-12-30, ADR-0327)

The code below `Elarion.Sql.Tenancy` moved from `Elarion.Sql`, where ADR-0305 had put it, to the package `Elarion.Tenancy`; the
namespace, the stream and the tables stayed. `Elarion.Sql` keeps `ITenantStoreProvider`, `TenantIds` and the new `TenantStoreSource`.
`AddElarionPostgreSqlTenantStores` and `UsePostgreSqlTenantStores` are `AddElarionTenantStores` and `UseTenantStores` over
`PostgreSqlTenantStores.On(…)`, and the SQLite pair the same over `SqliteTenantStores.In(…)`, so that no database package references
the package. `TenantStoreComposition` is gone; its check is in `UseTenantStores`. The tables above name the calls as they were built.
