---
type: Plan
title: "Plan 0037: the gaps of a store per tenant"
description: "How spec 0037 is built: the actor stream in the catalog's set and the snapshot store on the catalog database, the PostgreSQL settings notifier's after-commit path for tenant stores, the tenant on the in-memory bus's envelope, TenantStoreTestFixture in Elarion.Testing.Sql, and the target options of the database commands over a grown ITenantStoreMigrator."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T09:00:00Z }
status: stable
---
# Plan 0037: the gaps of a store per tenant

How [spec 0037](0037-tenant-store-gaps.md) is built. The decisions and their rejected alternatives are in
[ADR-0166](../docs/decisions/0166-the-gaps-of-a-store-per-tenant-are-closed.md). One commit per item.

## Actor snapshots (FR-001, FR-002)

- `Elarion.Actors.PostgreSql`: `ActorSnapshotMigrations.Stream` gets `Store = MigrationStore.Catalog`;
  `PostgreSqlActorSnapshotStore` opens its per-operation session on the scope's `ISqlCatalogDatabase`
  (`SqlCatalogDatabaseExtensions.OpenSessionAsync`) instead of `ISqlDatabase`.
- Tests: the stream's store (unit), the store asks the catalog database and never the tenant's (unit, with a data source
  that records the call), and an integration test on `AddElarionPostgreSqlTenantStores` that writes and reads a snapshot
  without a tenant and finds the table in the catalog only.

## Settings notifications (FR-003, FR-004)

- `Elarion.Settings.Sql`: `InternalsVisibleTo` for `Elarion.Settings.PostgreSql`.
- `Elarion.Settings.PostgreSql`: `PostgreSqlTransactionalSettingsChangeNotifier` becomes scoped and takes the scope's
  `ISqlCatalogSession` and the in-process `SessionSettingsChangeNotifier`. When the write's session is the catalog
  session it issues `pg_notify` on it; otherwise it hands the write to the in-process notifier, which defers to the
  commit and publishes through `ISettingsChangePublisher`, the PostgreSQL source, whose connection is the catalog's.
- Tests: on SQLite tenant stores with a recording publisher (no PostgreSQL needed): a write inside `acme` publishes at
  once outside a transaction, after commit inside one, never on rollback; an integration test on PostgreSQL tenant
  stores where a watch fires for a write in a tenant store.

## In-memory bus (FR-005)

- `Elarion.Messaging.InMemory`: `EventEnvelope` gets `TenantId`; `InMemoryIntegrationEventBus` reads the scope's
  `ITenantContext` (optional) at publish, skipping a system scope; `EventDispatchPump` enters the tenant in the delivery
  scope.
- Tests: in `InMemoryEventBusTests`, a consumer sees the publisher's tenant, and none without one.

## Database commands (FR-008 to FR-010)

- `Elarion.Migrations`: `ITenantStoreMigrator` gets `ListTenantsAsync`, `OpenAsync(tenantId)` returning a
  `TenantStoreTarget` (tenant id, runner that records the position, scoped services, database tools, `ResetAsync`) and
  `DropStoresAsync`. `ElarionCommands` reads the target options, refuses them without a migrator, and runs migrate,
  status (drift filtered to the target's streams), seed and reset per target. `SchemaDrift` gets an internal overload over
  a runner and tools.
- `Elarion.Sql.Tenancy`: `ITenantStoreProvider.CreateTools(location, dataSource)`; `TenantStores` implements the new members.
- `Elarion.Sql.PostgreSql`, `Elarion.Sql.Sqlite`: `CreateTools` over a tenant's database or file.
- Tests: the commands on SQLite tenant stores (status, migrate per target, seed per tenant, reset per tenant, the
  refusals); the refusals on a host with one database.

## Test fixture (FR-006, FR-007)

- `Elarion.Testing.Sql`: references `Elarion.Sql.Tenancy`. `ElarionTestFixture` gets protected hooks for the reset and
  the scope; `ElarionTestDatabase` gets `TenantDirectory` and checks the host through the catalog database;
  `TenantStoreTestFixture` declares tenants and resets them through an internal `TenantStores.ResetForTestsAsync`
  (`InternalsVisibleTo` for `Elarion.Testing.Sql`). `SqliteTestServer` deletes the tenant folder beside a file;
  `PostgreSqlTestServer` drops the databases named after a catalog with it.
- Tests: the fixture on SQLite (initialize, reset after writes, a provisioned tenant and a suspension, a rolled-back
  tenant scope) and on PostgreSQL (integration); the settings and actor tests of this plan use it where it removes setup.

## Documentation

ADR-0166; notes in ADR-0160 and ADR-0164; spec 0033's out-of-scope list; `tenant-stores.mdx`, `testing.mdx`,
`commands.mdx`, the actor and settings pages; `packages.mdx` for the new dependency of `Elarion.Testing.Sql`;
`CHANGELOG.md`.
