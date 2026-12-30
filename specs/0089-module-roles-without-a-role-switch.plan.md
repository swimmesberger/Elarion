---
type: Plan
title: "Plan 0089: module roles without a role switch"
description: "How spec 0089 is built: the role statements leave the SQL session and ModuleCode leaves every runtime and generator, db migrate grants the login every role with INHERIT and hands over what a code step created, a host that runs as a module gets the role as a start-up option of its connections while migrations connect as the login, ELMOD035 reports what the relation scanner skips, and the tenant setting keeps the statement hook."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T09:40:00Z }
status: stable
---
# Plan 0089: module roles without a role switch

Builds [spec 0089](0089-module-roles-without-a-role-switch.md). The decision is
[ADR-0248](../docs/decisions/0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md). The plan was
written from the code at the head of `feat/operation-is-the-way-in`. What the design takes from PostgreSQL was run
with `psql` on PostgreSQL 18.7 before the spec was approved; what that did not cover is listed under
[Not verified](#not-verified).

## What the code does today

- **The value.** `ModuleCode` (`src/Elarion.Abstractions/Modules/ModuleCode.cs`) is an `AsyncLocal<Type?>` with
  `Enter`, `EnterIfTracked` and the marker `ModuleCodeTracking`. Its one reader is
  `PostgreSqlModuleRoles.CurrentRole()` (`src/Elarion.Sql.PostgreSql`), which maps the type to a stream by assembly
  and longest namespace and falls back to the application's role.
- **The entries.** 25 calls in 21 files: `ModuleCodeDecorator`, `StreamModuleCodeDecorator`,
  `ModuleCodeAsyncEnumerable`, `ModuleHostedService` (`src/Elarion`), `NodeTimerService`, `InMemoryDomainEventBus`,
  `EventDispatchPump`, `OutboxEventDispatcher`, `ActorCell`, `DurableObjectRuntime` (four), the WebSocket endpoint,
  the TCP listener, dialer and endpoints, `ClientConnectionRegistry.AsObserver`, `ElarionEndpointMap` with
  `ModuleCodeMetadata`, `MigrationRunner.ApplyAsync` and `SeedDataServiceProviderExtensions.SeedAsync`.
- **Generated code.** `AppendModuleCodeDecorator` (`HandlerRegistrationGenerator.Emit.cs`), its twin in
  `StreamHandlerRegistrationGenerator.cs`, the forwarders of `ModuleContractForwarders.cs` (with `ELSG021`) that
  `ModuleServiceRegistrationGenerator.cs` registers through `ModuleContractServiceDescriptor`, the hosted service
  through `ModuleHostedService.For`, and the route metadata in `AppModuleDiscoveryGenerator.cs`.
- **The switch in the SQL layer.** `ISqlSessionRoles`, `ISqlDatabaseRoles` and `SqlSessionRoleStatements`
  (`src/Elarion.Sql`); in `SqlSession` the constructor parameter `roles`, `_sessionRole`, `_transactionRole`,
  `_savepointRoles`, `ApplyRoleAsync`, `RoleStatement`, `Applied`, `RestoreTransactionRoleAsync` and the savepoint
  pair; the same in `OwnedSqlSession`, `OwnedSqlTransaction` and `SqlDatabaseExtensions`; the `roles` parameter of
  `DataSourceSqlDatabase`, `DataSourceOwnStoreDatabase`, `RoutedOwnStoreDatabase` and `TenantStoreDatabase`; the two
  interceptors in `src/Elarion.EntityFrameworkCore.UnitOfWork/SessionRoleInterceptors.cs`, attached in
  `DbContextServiceCollectionExtensions.cs` only when `ISqlSessionRoles` is registered.
- **The tenant setting shares the hook.** `PrepareStatement`, `PrepareStatementAsync` and `ReleaseConnection` of the
  session also set and clear `elarion.tenant` (ADR-0190). Nothing but those interceptors calls them, so on a host with
  `EnforceTenantRows()` and without module boundaries an EF Core command outside a session transaction gets no tenant
  setting and the policy shows it no row. This is read from the code and has no test.
- **The roles.** `ModuleRolePlan`, `ModuleRoleProvisioner`, `ModuleRoleNames` and `PostgreSqlModuleBoundaryOptions`
  (`src/Elarion.Sql.PostgreSql`), called by `PostgreSqlMigrationSession` through the stream hooks of
  `IMigrationSession`. The login gets `INHERIT FALSE, SET TRUE` on a module's role and `INHERIT TRUE` on the
  application's. Objects the login owns in a schema are handed to the schema's role in `BeginAsync`, before the
  streams run. `db migrate` takes its connection from the application's data source.
- **At start.** `ModuleBoundaryLoginCheck` warns about a login that is a superuser or has `BYPASSRLS`.
- **Diagnostics.** `ELMOD028` (`ModuleConnectionAnalyzer.cs`), `ELMOD029` and `ELMOD030` (`ModuleReadDiscovery.cs`).
  `SqlRelationScanner` skips a name next to a `Hole` or a format placeholder and a name before a dot that leads
  nowhere, and reports nothing for it.
- **The test fixture.** `ElarionTestFixture` starts the host, then migrates through the host's services, and resets a
  reused database through the host's data source (`ElarionTestDatabase.ResetAsync`).

## What changes

| Where | Change |
| --- | --- |
| `Elarion.Sql.PostgreSql`, the builder | `EnforceModuleBoundaries` becomes `UseModuleRoles(Action<PostgreSqlModuleRoleOptions>?)`; the options keep `RolePrefix` and gain `RunAs`, a module's name as `[AppModule]` declares it. The registration adds the options and nothing else: no `ModuleCodeTracking`, no `ISqlSessionRoles`, no login check |
| `ModuleRolePlan.MembershipStatements` | `INHERIT TRUE, SET TRUE` for every role (FR-007). The same statement changes an existing membership |
| `ModuleRoleProvisioner.CompleteAsync` | as the login, hand the schema's objects that the login owns to the module's role, then enter the role and grant the surface (FR-009). `TransferOwnershipAsync` exists and is reused |
| `BuildDataSource` | with `RunAs`, resolve the role (`ModuleRoleNames.Module(prefix, schema)` of the composed module of that name) and add `-c role=<name>` to the connection string's `Options`, after the application's `configure`, with every whitespace character and a backslash in the name escaped (FR-011). `PostgreSqlTenantStores.CreateDataSource` calls the same method |
| the migration factory | with `RunAs`, `PostgreSqlMigrationDatabase` is built over the connection string without the option, which opens an unpooled connection, as its connection-string constructor already does (FR-014). The same for a tenant store's migration, since ADR-0320 over the data source of `CreateDirectDataSource`, which is the login's |
| at start | `RunAs` that names no composed module with a schema, and `RunAs` beside a data source the application handed to `AddElarionPostgreSql`, stop the host with their message (FR-015, FR-016); the factory of the data source throws the same message when it is resolved first |
| `Elarion.Sql` | delete `ISqlSessionRoles.cs` and `SqlSessionRoleStatements.cs`; remove the role state and statements from `SqlSession`, `OwnedSqlSession`, `OwnedSqlTransaction`, `SqlDatabaseExtensions` and the four database handles, and the `roles` argument from the registrations. The tenant half of each method stays as it is |
| `Elarion.EntityFrameworkCore.UnitOfWork` | the interceptors are renamed after what they do now (`SessionStatementInterceptors.cs`) and attached when `SqlTenantRowsSetting` is registered (FR-020) |
| `Elarion.Abstractions`, `Elarion` | delete `ModuleCode.cs`, `ModuleCodeDecorator.cs`, `StreamModuleCodeDecorator.cs`, `ModuleCodeAsyncEnumerable.cs`, `ModuleHostedService.cs`, `ModuleContractServiceDescriptor.cs`; `ElarionHostRequirements` and `ElarionCompositionDocument` read the implementation from the plain descriptor again |
| every runtime | delete the entry and what it captured for it, in the files listed above; `ClientConnectionRegistry` loses the `ModuleCodeTracking` parameter, `ElarionEndpointMap` its convention, `Elarion.AspNetCore` `ModuleCodeMetadata.cs` |
| the generators | remove `AppendModuleCodeDecorator` and its stream twin; delete `ModuleContractForwarders.cs` and register a contract as the generator did before it; register a module's hosted service directly; emit a module's routes without the metadata; delete `ModuleConnectionAnalyzer.cs`. `AnalyzerReleases.Unshipped.md` lists `ELMOD028` and `ELSG021` as removed and `ELMOD035` as new |
| `SqlRelationScanner`, `ModuleReadDiscovery` | the scanner returns the place of a name it skips because the text holds only a part; `ModuleReadDiscovery` reports it as `ELMOD035`, beside `ELMOD030` and with its severity handling, once per text (FR-017, FR-018) |
| `Elarion.Sql.PostgreSql` | delete `PostgreSqlModuleRoles.cs` and `ModuleBoundaryLoginCheck.cs` |
| `Elarion.Testing.Sql` | `ElarionTestDatabase.ResetAsync` connects by the leased database's own connection string, so it works on a host that runs as a module (FR-030) |
| samples, template, skill | `UseModuleRoles()` in both TimeTracking hosts and its README; `TimeTrackingHost` gains a factory for a host that runs as a module and `StatisticsTests` uses it in place of `ModuleCode.Enter`; `RunAs` in the reference host of `samples/Billing/suite/time-tracking` and of `src/Elarion.Templates/content/elarion-module`; `.agents/skills/elarion/SKILL.md` |
| pages | `docs/capabilities/migrations.mdx` (Module roles), `docs/concepts/modules.mdx` (Reading it, Enforced by the database), `docs/concepts/cross-module-communication.mdx`, `docs/concepts/services.mdx` (Hosted services), `docs/reference/configuration.mdx`, `attributes.mdx`, `diagnostics.mdx`; `docs/consolidation.md`, `docs/packaged-modules.md` |
| records | `GLOSSARY.md` (module role, module boundary; module code goes; the proposed term loses its mark), `CHANGELOG.md`, spec 0039 (below), a note at the top of ADR-0172 and ADR-0181 that names ADR-0248, the log |

**Spec 0039.** FR-025, FR-026, FR-029, FR-030 and FR-031 take the new name. FR-027, FR-028, FR-032, FR-033 and
FR-036 to FR-038 go, with their scenarios under "Enforce module boundaries in PostgreSQL" and "Close the edges
ordinary code goes around". FR-039 (`ELMOD029`) stays. FR-043 stays: a completed name is still not reported as a read
of the part the text holds, and `ELMOD035` says that the build could not read it. The scenario that ends in "the
database refuses such a read" now names a host that runs as the module.

## Slices

Each ends with a green build and the tests that need no database; the tests that need PostgreSQL run in CI.

1. **The proof.** Run with `psql` on PostgreSQL 18.7 on 2026-12-21, on a cluster made for it: a connection opened
   with a `role` start-up option runs under that role again after `SET ROLE` to another role and `DISCARD ALL`, after
   `SET SESSION AUTHORIZATION DEFAULT` with `RESET ALL`, after `RESET ROLE`, and after a transaction with
   `SET LOCAL ROLE`; it reads its own table and another module's surface and is refused a private table, with a
   superuser login too; and granting a membership again with `INHERIT TRUE` changes a membership that did not
   inherit, after which the login reads every module's tables and can hand a table it created to a module's role.
   The same two facts are kept as PostgreSQL tests, written in slices 3 and 6, which run them through the driver's
   pool and on the version of continuous integration.
2. **The tenant setting keeps its hook.** The interceptors are attached by `SqlTenantRowsSetting`. Covers FR-020.
   Independent of the rest; it is a defect today.
3. **Roles the login inherits.** `UseModuleRoles`, the options type, the membership, the hand-over after a stream.
   The switch still runs and still narrows each statement, so every existing test holds. Covers FR-001 to FR-003,
   FR-007 to FR-010, FR-021.
4. **The switch leaves the SQL layer.** `Elarion.Sql`, the EF Core interceptors' role half, `PostgreSqlModuleRoles`,
   the login check. `ModuleCode` has no reader after this slice. Covers FR-004, FR-023 (the warning at start).
5. **`ModuleCode` leaves.** The entries, the stages, the forwarders, the wrappers, the metadata, `ELMOD028`,
   `ELSG021`. Covers FR-005, FR-006, FR-022, FR-023.
6. **A host that runs as a module.** The start-up option, the migration connection, the two refusals at start, the
   test fixture's reset. Covers FR-011 to FR-016, FR-030.
7. **`ELMOD035`.** Covers FR-017 to FR-019.
8. **Samples, template, skill, pages and records.** Covers FR-024 to FR-029.

Spec 0088 edits the same runtimes: most entries of `ModuleCode` stand next to an `ApplicationCall.Begin()`. The two
specs are built one after the other, never side by side. Slices 4 and 5 here only delete lines there, so this spec
goes first if both are approved.

## Choices, as revisable

- **`RunAs` takes the module's name.** The same string as `[AppModule("Name")]`, `[OptionalSource("Name")]` and the
  switches in configuration, checked against the composition at start. A typed form can be added without changing
  this one.
- **The role is a start-up option, not a statement.** A statement when a connection is rented is the round trip the
  decision removes, and the pool's reset would undo a statement at physical open.
- **Migrations connect unpooled on a host that runs as a module.** A connection with the option cannot open before
  the role exists, and `db migrate` creates the role. One short connection of the login is what the connection-string
  constructor of the migration database already does.
- **Services that run a database command do not serve, so they do not run as the module.** `ElarionCommands` builds
  every provider of a command from a copy of the application's registrations and adds `DatabaseCommandServices` to the
  copy; `RunAsModuleRole` adds no start-up role where it is registered, and the migration factory then migrates over
  the data source as on a host that runs as no module. `db migrate`, `db seed`, `db reset`, `db drop-stream` and the
  others connect as the login throughout, a code step, required data and a seed with a session of their own included.
  Rejected: the role of a step's stream for the session it resolves (out of scope, a seam the session does not have);
  leaving commands under the host's role (a step or a seed of another composed module is refused its own tables, so
  `db migrate` would not work as on a host that does not run as a module, FR-014). Where services that serve
  migrate, a migration at start, the test fixture and a store per tenant a serving host migrates at run time, a step
  that resolves a session of its own still runs under the host's role.
- **A seed is application code.** One that the host's own services run (a test's `SeedAsync`) runs under the module's
  role on a host that runs as a module, and a seed of another module is refused there; `db seed` runs it as the login.
- **A data source the framework builds over the application's database carries the role; the connections that make
  or drop roles and databases do not.** The host's data source and each tenant store's carry it, and with them every
  listener on them: client events by default, and the hints. The migration's connection, the maintenance connection of a
  store per tenant, and the data source `AddElarionPostgreSqlSettingsChanges(connectionString)` and
  `AddElarionPostgreSqlClientEvents(connectionString)` build over a connection string handed to them stay the login's:
  the last only listen and probe, read no table, and their packages do not reference `Elarion.Sql.PostgreSql`, so a
  role would hold nothing back and cost a reference. Rejected: the role on those two (a dependency for no refusal).
  Every hosted service that opens a connection at start was read: the listeners, the job worker, the outbox delivery,
  node timers and the settings refresher log a failed open and try again; the tenant-rows login check, the
  re-protection of secret settings and the Web Push key warm-up log it and give up what they do once; none stops the
  host on a database whose roles `db migrate` has not created yet.
- **`ELMOD035` is reported once per text**, at the first name the text completes, not once per hole.
- **`ELMOD028` is deleted, not narrowed** to connections built from a connection string: such code goes around the
  unit of work and the tenant setting as well, and no module rule is the place to say so.
- **The test fixture always resets by the database's own connection**, not only on a host that runs as a module: one
  path, and the reset never depended on the application's role.

## Tests

By scenario of the spec; "PG" needs PostgreSQL and runs in CI.

| Scenario | Test | Where |
| --- | --- | --- |
| no role statement in a host of several modules | `AHostWithModuleRoles_SendsNoRoleStatement_InATransactionAndOutsideOne` over the recording connection; `…_CostsNoMoreStatementsThanAHostWithoutThem` with `SqlStatementLog` (PG) | `Sql/ModuleRoleSessionTests.cs`, in place of `SqlSessionRoleTests.cs` |
| a contract is the implementation | `AModuleContract_ResolvesToItsImplementation` | `Services/ModuleServiceRegistrationTests` and the generator's snapshot |
| a hosted service is the service | `AModulesBackgroundService_IsRegisteredAsItself` | `Generators/ModuleServiceRegistrationGeneratorTests.cs` |
| without the switch nothing changes; SQLite throws | `WithoutModuleRoles_NoRoleIsCreated`, `UseModuleRoles_OnSqlite_ThrowsAndNamesIt` | `Sql/ModuleRoleSessionTests.cs` |
| the login inherits every role | `TheLogin_InheritsEveryRole` (statement text); `Migrate_MakesTheLoginInheritARoleItDidNotInherit` (PG) | `Sql/ModuleRolePlanTests.cs`, `Sql/PostgreSqlModuleRoleTests.cs` |
| a script that crosses a boundary is refused | `AMigrationScript_ThatReadsAnotherModulesPrivateTable_IsRefused` (PG) | `Sql/PostgreSqlModuleRoleTests.cs` |
| a code step's table is the role's | `ACodeStepWithASessionOfItsOwn_LeavesObjectsItsStreamsRoleOwns` (PG), the existing test with its new cause | same |
| a host that runs as a module is refused | `AHostThatRunsAsAModule_ReadsTheSurfaceAndItsOwnTables_AndIsRefusedAPrivateOne`, `…_IsRefusedEvenWithASuperuserLogin`, `…_KeepsItsRoleAfterTheConnectionWentBackToThePool` (PG) | same |
| `db migrate` on such a host | `Migrate_OnAHostThatRunsAsAModule_CreatesTheRolesFirst` (PG) | same |
| the two refusals at start | `RunAs_AModuleTheHostDoesNotCompose_StopsTheHost`, `RunAs_BesideADataSourceOfTheApplication_StopsTheHost`; `TheDataSource_CarriesTheRoleAsAStartupOption` (the connection string) | `Sql/ModuleRoleSessionTests.cs` |
| a store per tenant | `ATenantStore_RunsAsTheModuleToo` (PG) | `Sql/PostgreSqlTenantStoreTests` |
| `ELMOD035` | `ARelationNameCompletedAtRunTime_IsWarned`, `…InAMigrationScript_IsWarned`, `AComputedValue_IsNotWarned`, `CodeInNoModule_IsNotWarned`, `TheWarning_StaysOneUnderTreatWarningsAsErrors` | `Generators/ModuleReadDiscoveryTests` |
| rows per tenant under EF Core | `AnEfCoreQueryOutsideATransaction_SeesTheTenantsRows_WithAndWithoutModuleRoles` (PG); `TheInterceptors_AreAttachedByTheTenantSetting` | `Sql/PostgreSqlTenantRowPolicyTests.cs`, the EF Core registration tests |
| the test fixture | `AFixtureOverAHostThatRunsAsAModule_MigratesAndResets` (PG) | `Testing/ElarionTestFixtureTests` |
| the sample | `TheDatabase_RefusesAHostThatRunsAsStatistics_ATableTimeTrackingKeepsPrivate` (PG) | `samples/TimeTracking/TimeTracking.Tests/StatisticsTests.cs` |

Deleted with what they test: `SqlSessionRoleTests.cs`, `ModuleCodeEntryTests.cs`, `ModuleCodeEndpointTests.cs`,
`ModuleContractCallTests.cs`, `ModuleHostedServiceTests.cs`, `ModuleContractCallGeneratorTests.cs`,
`ModuleConnectionAnalyzerTests.cs`, and the assertions on the stage, the wrapper and the metadata in the generator
tests, `NodeTimerTests.cs`, `ConnectionSocketEndpointTests.cs` and `CompositionDocumentTests.cs`.
`PostgreSqlModuleBoundaryTests.cs` becomes `PostgreSqlModuleRoleTests.cs`: its tests of the roles stay, its tests of
the switch and of the login check go.

## Not verified

Slice 1 ran the statements with `psql` on PostgreSQL 18.7. Open after it:

- **The start-up role through the driver's pool, and on PostgreSQL 16**, the minimum (ADR-0177). The statements
  Npgsql's reset sends were run by hand and leave the start-up role in force; that Npgsql sends them, and that the
  older version answers the same, is for the PostgreSQL tests. Minor releases have changed how a `role` default is
  restored. If it does not hold there, the fallback to weigh is a data source with `No Reset On Close` whose role is
  set once per physical connection; the session already clears the tenant setting itself.
- **A connection whose start-up role does not exist fails to open** with "role does not exist"; its SQLSTATE was not
  read. The fixture starts the host before it migrates, so on a new cluster the host's background work meets that
  failure until the migration has run. It meets "relation does not exist" there today. Read worker by worker since:
  each logs a failed open and tries again or gives up a one-time check, none stops the host (see the choice on data
  sources above); that the driver's error is the one they meet was not run.
- **`SET ROLE NONE` takes a connection with a start-up role back to the login**, and `RESET ROLE` does not. Code on a
  host that runs as a module can therefore leave the role on purpose; the migration connection of such a host
  carries no start-up role, so its `RESET ROLE` is the login.
- **`Options` of the slim data source builder** reaches the start-up packet unchanged, also with multiplexing off and
  on, and how a role name with a space has to be escaped there.
- **The data sources that only listen** run no statement that needs a module's rights.
- **The scanner knows the place of a skipped name precisely enough** for a warning inside an interpolated string.
- **The tenant setting under EF Core** is missing today outside a transaction: read from the code.
