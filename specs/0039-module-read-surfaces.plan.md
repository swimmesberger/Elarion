---
type: Plan
title: "Plan 0039: module read surfaces"
description: "How spec 0039 is built: the lexical relation scanner and the read model in Elarion.Generators with their manifest keys and ELMOD020 to ELMOD027, read dependencies in the bootstrapper's module order and the streams' DependsOn, OptionalSourceGateDecorator, the cross-module drift errors of Elarion.Sql.Generators, the composition-change commands of Elarion.Migrations, the role plan and provisioner of Elarion.Sql.PostgreSql with ModuleCode and the session's role switch, and the generated contract forwarders."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T22:00:00Z }
status: stable
---
# Plan 0039: module read surfaces

How [spec 0039](0039-module-read-surfaces.md) is built. The decisions and their rejected alternatives are in
[ADR-0171](../docs/decisions/0171-modules-read-each-other-through-read-surfaces.md) and
[ADR-0172](../docs/decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md). One commit per section, in this
order: composition changes, read surfaces and derived reads, the drift errors, roles, the sample, the contract
forwarders.

## Composition changes (FR-020 to FR-024)

- `Elarion.Migrations`: `MigrationPlan` compares each stream's recorded history with the newest version the plan knows
  (versioned steps and baseline scripts); a higher one is a validation error unless `MigrationOptions.AheadOfPlan` is
  `AheadOfPlanPolicy.Ignore`. `MigrationValidationResult.Orphaned` lists the histories no stream of the plan keeps;
  `IMigrationRunner.FindOrphanedStreamsAsync` and `DropStreamAsync`; `IMigrationSession.FindHistoriesAsync` and
  `DropStreamAsync` as default interface members for a provider. `db drop-stream` in `ElarionCommands`.
- Providers: PostgreSQL drops the schema `CASCADE` (refusing `public` and the application's schema), SQLite the history
  table only. `Elarion.Sql.Tenancy` visits the catalog and every active tenant's store.
- Tests: `MigrationPlannerTests` (ahead of the plan), `StreamCompositionScenarios` run by `SqliteStreamCompositionTests`
  and `PostgreSqlStreamCompositionTests`, `TenantStoreCommandTests`.

## Read surfaces and derived reads (FR-001 to FR-015, FR-034, FR-035, FR-040 to FR-043)

- `Elarion.Abstractions`: `ReadSurfaceAttribute` (class or assembly, several), `OptionalSourceAttribute` (class),
  `ExternalSchemaAttribute` (assembly, several).
- `Elarion.Generators`:
  - `SqlRelationScanner`: a tokenizer that skips comments and string literals, scans `$tag$` bodies, folds unquoted
    identifiers and keeps quoted ones, and reports `schema.name` after the read and write keywords; a `FROM` inside
    parentheses that do not open a query (a function's arguments) is skipped, and `StartsLikeSql` tells SQL text in a
    C# string from prose by its first word. Since ADR-0182 it also reports names without a schema on request, with the
    search path a `SET search_path`, `RESET search_path` or `set_config('search_path', …)` earlier in the text left,
    when they read like a relation (no keyword, CTE, transition table or function; followed by what may follow a
    relation after the keyword); `COPY name FROM`/`TO`, `CREATE`/`DROP`/`ALTER TRIGGER … ON name`, and a function or
    `DO` body in a string literal; and skips a name next to a computed value (`SqlRelationScanner.Hole`, which the
    callers no longer pad with spaces), a `{`, `}` or `%`, or a dot that leads nowhere.
  - `ModuleReadDiscovery`: collects a module's SQL text (string literals, interpolated text parts, `+` concatenations,
    `[SqlRecord]` tables, `.sql` AdditionalFiles placed by their embedded resource name), attributes each relation to
    the module whose schema it is in, checks reads against the visible surface, and writes the manifest keys
    `Elarion.Manifest.ReadSurface.v1`, `Elarion.Manifest.Reads.v1` (module, relation, read or write, code or script,
    owner as seen, optional sources of the type) and `Elarion.Manifest.OptionalSource.v1`. It reads the schema
    snapshot (`elarion-sql-schema.json`, a PostgreSQL one, through `SnapshotJson`, moved here from
    `Elarion.Sql.Generators` and linked back) for its relations and `defaultSchema`, and resolves each name without a
    schema with `NameResolver` (ADR-0182): resolved to the application's schema or to nothing, it is no module's;
    resolved to several schemas, one another module's, `ELMOD030` (warning). `ModuleReadManifestGenerator`
    reports `ELMOD020`–`ELMOD023`, `ELMOD026` and `ELMOD030` in the module's build.
  - The bootstrapper (`AppModuleDiscoveryGenerator`) reads every composed assembly's manifest and the
    `[assembly: ExternalSchema]` of the host and its references, reports `ELMOD024`, `ELMOD025` and `ELMOD027`, adds
    read dependencies to the module order and the cycle report (`ELMOD009`), to each stream's `DependsOn` and
    `ReadSurface`, and to the composition description; it leaves `ModuleSwitch.DependsOn` alone.
  - `HandlerRegistrationGenerator` emits `OptionalSourceGateDecorator<,>` for a handler with `[OptionalSource]`, at the
    feature gate's place.
- `Elarion`: `OptionalSourceGateDecorator` decides once per chain from `ElarionCompositionDescription`;
  `ElarionComposedModule.Reads`, `OptionalReads`, `ReadSurface`; the document writes `reads`, `optionalReads`,
  `readSurface`. `Elarion.Migrations`: `MigrationStream.ReadSurface`.
- Tests: `ModuleReadSurfaceGeneratorTests` (diagnostics, manifest, order, cache reuse; names without a schema,
  `COPY`, triggers and names built at run time in its `.Names` part),
  `OptionalSourceGateDecoratorTests`, `CompositionDocumentTests`, `AppModuleDiscoveryGeneratorCacheTests`.

## Drift errors for a read of another module's surface (FR-016 to FR-019)

- `Elarion.Sql.Generators`: `SqlRecordMapperGenerator.ReadSurfaces` reads the surfaces of the compilation and its
  references (attributes and manifests) and tells a statement or record over another module's surface (a module other
  than the one whose namespace holds the calling type, or code in no module) from any other; such a one reports
  `ELSQL043` or `ELSQL044` where any other reports `ELSQL041`, `ELSQL028` or `ELSQL030`, and `ELSQL045` once for a
  project without a snapshot.
- `buildTransitive/Elarion.Sql.targets`: the `ElarionSqlSnapshotBuild` property, passed to the generator, and
  `ELSQL045` in `WarningsNotAsErrors`.
- Tests: `SqlReadSurfaceDriftGeneratorTests` (a view dropped, a column renamed or retyped, a packaged reader against the
  application's snapshot, the snapshot escape, the view nullability gap).

## Roles (FR-025 to FR-030, FR-032, FR-033)

[Spec 0089](0089-module-roles-without-a-role-switch.md) removed the role switch and everything this section, the
contract forwarders and the edges below build for it (FR-027, FR-028, FR-032, FR-033, FR-036 to FR-038); what stays is
the roles, their grants and the streams that migrate under them, and `ELMOD029`. The section records how it was built.

- `Elarion.Abstractions`: `ModuleCode` (an `AsyncLocal<Type?>`, `Enter`, `EnterIfTracked`) and `ModuleCodeTracking`.
  It sits in Abstractions because `Elarion.Sql` reads it and may not reference core (ADR-0034); the cost is a runtime
  type in the contracts package.
- `Elarion`: `ModuleCodeDecorator`, emitted by `HandlerRegistrationGenerator` just inside observability while the host
  registers `ModuleCodeTracking`; the in-memory domain event bus, `OutboxEventDispatcher`, `EventDispatchPump` and
  `InMemoryScheduler` enter module code around each consumer or job; `StreamModuleCodeDecorator`, emitted by
  `StreamHandlerRegistrationGenerator` just inside observability, around a stream's startup and each step.
- Elsewhere, `ModuleCode.EnterIfTracked` around: an actor's run loop (`ActorCell`, the actor's type); a connection
  (`ConnectionSocketEndpointRouteBuilderExtensions`, the TCP listener, dialer and endpoints, the handler's type) and
  each `ClientConnectionRegistry` observer (its own type); a code step (`MigrationRunner`, the step's owner type) and a
  seed (`SeedDataServiceProviderExtensions.SeedAsync`, the seed's type).
- `Elarion.Sql`: `ISqlSessionRoles` (the role for the code that runs now); `SqlSession` tracks a session role and a
  transaction role and sends `SET ROLE`, `SET LOCAL ROLE` or `RESET ROLE` before handing out the connection;
  `ISqlSessionParticipant` and the `ISqlSessionEnlistment` members `PrepareStatement[Async]` and `ReleaseConnection`
  for participants. `SqlSessionRoleStatements` holds the switch statements both session kinds share;
  `OwnedSqlSession` and `OwnedSqlTransaction` take the roles, which the framework's handles carry
  (`ISqlDatabaseRoles`), so a one-shot session switches too.
- `Elarion.EntityFrameworkCore.UnitOfWork`: `SessionRoleInterceptors` switch an enlisted context before each command.
- `Elarion.Migrations`: the `IMigrationSession` hooks `BeginPlanAsync`, `EnterStreamAsync`, `CompleteStreamAsync`,
  `EndPlanAsync` with `MigrationSessionPlan`, called by `MigrationRunner` around the plan and each stream.
- `Elarion.Sql.PostgreSql`: `ModuleRoleNames` (prefix, `$app`, 63-byte fit), `ModuleRolePlan` (pure: the roles and
  every statement, derived from the plan), `ModuleRoleProvisioner` (runs them on the migration session, ownership
  transfer, role races retried, `DropRoleAsync`), `PostgreSqlModuleRoles` (type to role by stream scope; code in no module gets `{prefix}$app`, never "no role"),
  `PostgreSqlModuleBoundaryOptions`, `EnforceModuleBoundaries` on `IElarionBuilder`; `PostgreSqlMigrationDatabase` and
  its factory take the options; `PostgreSqlTenantStores` passes them to every tenant database.
- The module template's `ReferenceHost` calls `EnforceModuleBoundaries()`.
- Tests: `ModuleRolePlanTests` (pure statements), `SqlSessionRoleTests` (a recording connection: role statements,
  savepoints, nesting, pool return, the builder on SQLite and PostgreSQL), `PostgreSqlModuleBoundaryTests` (a real
  server with two modules, `BoundarySteps/BillingStep` and `ShippingStep`, written against the test container; it runs
  in CI), `ModuleCodeEntryTests` (streams, actors, observers, code steps and seeds enter their module's code).

## Contract forwarders (FR-027, FR-028)

- `Elarion.Generators`: `ModuleContractForwarders` builds, for each module contract a module's `[Service]` is registered
  under, a forwarder class `{Service}ServiceRegistration.ContractCall_{Contract}` that implements every member
  explicitly and enters the implementation's module code around the call, without an async state machine; an
  `IAsyncEnumerable<T>` result is wrapped in `ModuleCodeAsyncEnumerable<T>` (new in `Elarion`). The registration
  registers the implementation as itself and the contract through a factory that returns the forwarder only while
  `ModuleCodeTracking` is registered. `ELSG021` for a contract with a static abstract or virtual member, a non-public
  member, an `init` accessor, a pointer or `__arglist`.
- Tests: `ModuleContractCallGeneratorTests` (every member shape compiles, which contracts are forwarded, `ELSG021`,
  cache reuse), `ModuleContractCallTests` (runtime: the callee's code inside the call, the caller's after it; the
  implementation itself without tracking).

## The edges ordinary code goes around (FR-036 to FR-039)

[ADR-0181](../docs/decisions/0181-the-module-boundary-stops-accidental-coupling.md). One commit per measure.

- Hosted services (FR-036): `ModuleHostedService.For` in `Elarion` (`Elarion.Modules`) returns the service itself without
  `ModuleCodeTracking`, else a wrapper: an `IHostedLifecycleService` that enters the module code around every lifecycle
  call, or, for a `BackgroundService`, a `BackgroundService` whose `ExecuteTask` is the inner one's.
  `ModuleServiceRegistrationGenerator` registers a module's hosted `[Service]` through it; a kernel service keeps the
  plain forwarder. Tests: `ModuleHostedServiceTests` (real generators, a real host), the generator test,
  `PostgreSqlModuleBoundaryTests` with `BoundarySteps/ShippingSweeper`.
- `ELMOD028` (FR-037): `ModuleConnectionAnalyzer` in `Elarion.Generators`, a `DiagnosticAnalyzer` on invocations and
  object creations, membership as `ModuleBoundaryAnalyzer` decides it (the module the assembly names, else the module
  whose namespace holds the containing type); generated code excluded. `buildTransitive/Elarion.targets` adds `ELMOD028`
  and `ELMOD029` to `WarningsNotAsErrors`. Tests: `ModuleConnectionAnalyzerTests`.
- The login check (FR-038): `ModuleBoundaryLoginCheck` in `Elarion.Sql.PostgreSql`, a `BackgroundService` that
  `AddPostgreSqlModuleBoundaries` registers; one `pg_roles` query on a connection of the data source, beside the start;
  the warning through `LoggerMessage.Define` with `EventId` 1. Tests: two facts in `PostgreSqlModuleBoundaryTests`, the
  container's superuser and a login created for the test.
- `ELMOD029` (FR-039): `SqlRelationScanner.FindSecurityDefiner` on the same tokens; `ModuleReadDiscovery.ReadScript`
  keeps a script that names no relation but declares one, and `Analyze` reports it for a migration script of a module.
  Tests: `ModuleReadSurfaceGeneratorTests`, which also gains the missing `ELMOD027` test for a migration script.

## Sample (FR-031)

- `samples/TimeTracking`: TimeTracking publishes `time_tracking.booked_hours` from its contract assembly (a view in
  `V2__publish_booked_hours.sql`); Payroll gets the `payroll` schema with the private `rates` table and the surface
  `payroll.hourly_rates`, and `payroll.setRate`; a new `Statistics` project, a composing module with its own view
  `statistics.hours_by_person` over the required source and an `[OptionalSource("Payroll")]` handler; the host calls
  `EnforceModuleBoundaries()`; the module projects import `Elarion.Sql.targets` and point `ElarionSqlSchemaSnapshot` at
  the host's snapshot.
- Tests: `StatisticsTests`, `ModuleCompositionTests`.

## Not built

- View column nullability on PostgreSQL: a proposal (describe `pg_get_viewdef` through the statement description of
  `db snapshot`) in ADR-0171.
