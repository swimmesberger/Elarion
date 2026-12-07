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
| Compose the host with a store per tenant (FR-012) | `TenantStoreCompositionTests`: `UseSqliteTenantStores_ComposesAHost_…`, `UsePostgreSqlTenantStores_ComposesAHost_…`, `ThePackageDefaults_PutEachStoreOnTheDatabaseItBelongsTo`, and the refusals without the catalog, the directory or the migration plan |

The PostgreSQL tests run on the shared Testcontainers server and export with the `pg_dump` on the machine's path.
