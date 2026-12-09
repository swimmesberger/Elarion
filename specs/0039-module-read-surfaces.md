---
type: Specification
title: "Spec 0039: module read surfaces"
description: "What a developer gets when modules read each other's data in the one database: a read surface a module publishes with [ReadSurface], private relations, read dependencies derived from the SQL, a host that refuses an uncomposed required source, optional sources behind a gate, a drift check that fails every reader of a changed surface, safe composition changes between deployments, and, opt-in on PostgreSQL, a database role per module that enforces the boundary at run time."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T22:00:00Z }
status: stable
---
# Spec 0039: module read surfaces

The baseline is the published page [Modules](../docs/concepts/modules.mdx) and the module migration streams of
[Migrations](../docs/capabilities/migrations.mdx#module-migration-streams). What becomes different: a module can read
and join another module's data in SQL through what that module publishes, the build knows and checks it, and a
PostgreSQL host can make the database refuse the rest. Why, and what was rejected, is in
[ADR-0171](../docs/decisions/0171-modules-read-each-other-through-read-surfaces.md) and
[ADR-0172](../docs/decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md).

## Intent

A developer writes a composing module, a statistics page or a report, that joins the data of several modules in one
statement in the application's one database. Each module that owns data publishes a read surface, usually views over
its private tables, as the read half of its public API; everything else in its schema stays private. The build derives
which modules a module reads from its SQL, orders the modules and their migration streams by it, reports a read of a
private relation, a write to another module's relation and a reader that a change of a surface breaks, and lets a
handler read a module the application may not compose. Composition changes between deployments keep every module's
data. On PostgreSQL a host may also give each module a database role, so the database refuses what the build could not
see.

## User scenarios

### Publish and read a read surface (P1)

A module owns its tables; another module reports over them.

- Given a module `Billing` with `[AppModule("Billing", Schema = "billing")]` and `[ReadSurface("billing.invoices")]`,
  and a module `Shipping` whose handler reads `billing.invoices` in SQL, when the application builds, then it builds,
  `Shipping` has a read dependency on `Billing`, and `Billing`'s modules and stream come first
  (`ModuleReadSurfaceGeneratorTests.ReadingThePublishedSurface_OrNoRelationOfAnotherModule_IsAllowed`,
  `ReadDependencies_OrderTheModulesAndTheirStreams_AndDescribeTheComposition_ButNotTheSwitches`).
- Given the same modules, when `Shipping` reads `billing.drafts`, which `Billing` does not publish, then the build
  reports `ELMOD020` (`ReadingARelationTheOwnerDoesNotPublish_IsReported`); a `[SqlRecord("billing.drafts")]` counts as
  the same read (`ARecordOfAnotherModulesRelation_IsARead`).
- Given `EXTRACT(year FROM billing.payments)` in a statement, or a string of prose such as
  `"Loaded the totals from billing.payments"`, when the module builds, then neither is a read; a subquery's
  `(SELECT … FROM billing.payments)` and a fragment that starts with `FROM` are
  (`ReadingThePublishedSurface_OrNoRelationOfAnotherModule_IsAllowed`,
  `ReadingARelationTheOwnerDoesNotPublish_IsReported`).
- Given the same modules, when `Shipping` inserts into, updates, deletes from, merges into or truncates
  `billing.invoices`, then the build reports `ELMOD021` (`WritingARelationOfAnotherModule_IsReported_PublishedOrNot`),
  and a write to its own schema builds (`WritingItsOwnSchema_IsAllowed`).
- Given a `[ReadSurface]` entry outside the module's schema, not `schema.name`, listed twice, or on a module without a
  schema, when the module builds, then it reports `ELMOD023` (`AnInvalidReadSurface_IsReported`,
  `AContractAssemblysSurface_IsCheckedAgainstItsModulesSchema_ByTheModulesBuild`).
- Given a project with the application's PostgreSQL schema snapshot, when `Shipping` names `drafts` without a schema
  and only `billing` holds a relation `drafts`, then the build reports `ELMOD020` as for `billing.drafts`, and
  `ELMOD021` for a write; a name the application's schema holds, a common table expression, a function and prose that
  only starts like SQL are no read, and a `SET search_path` earlier in the text decides first
  (`ANameWithoutASchema_IsResolvedLikeTheApplicationsConnection`,
  `ANameWithoutASchema_ThatIsNoOtherModulesRelation_IsNotReported`, `ASearchPathTheTextSets_DecidesFirst`,
  `ANameWithoutASchema_InARecordAndAMigrationScript_IsResolvedToo`); when several schemas hold it, one of them another
  module's, then it warns `ELMOD030` (`ANameSeveralSchemasHold_IsReportedAmbiguous_WhenOneIsAnotherModules`).
- Given `COPY billing.drafts FROM STDIN` or `TO STDOUT`, or a migration script of `Shipping` that creates or drops a
  trigger on `billing.invoices`, or a function body, dollar-quoted or a string, that writes it, when the module builds,
  then it reports `ELMOD021` for a write and `ELMOD020` for a read of a private relation
  (`Copy_ReadsOrWritesTheRelationItNames`, `AMigrationScript_ThatHooksOrWritesAnotherModulesTable_IsReported`).
- Given a name the code completes at run time (`$"… FROM billing.{table}"`, `"… FROM billing." + table`, a `{0}`
  placeholder, PL/pgSQL's `EXECUTE`), when the module builds, then nothing is reported for the part the text holds
  (`ANameTheCodeBuildsAtRunTime_IsNotReported`, `DynamicSqlInAMigrationScript_IsNotReported`); on a host with
  `EnforceModuleBoundaries()` the database refuses such a read of a private table.
- Given a packaged module that sees only the owner's contract assembly, when the host builds, then a read of a private
  relation recorded in the module's manifest is `ELMOD025`
  (`TheManifest_RecordsTheSurface_TheReads_AndTheOptionalSources`,
  `AReadTheReadersBuildCouldNotCheck_IsCheckedByTheHost`).
- Given the composed modules, when `dotnet run -- composition` runs, then each module lists `reads`, `optionalReads` and
  `readSurface` (`CompositionDocumentTests.TheDocument_SaysWhatTheHostComposes_FromTheBuildAndTheRegistrations`,
  `StatisticsTests.TheCompositionDescription_ShowsWhatStatisticsReads_RequiredAndOptional`).

### Refuse a host without a required source (P1)

- Given a module that reads `billing.invoices` outside an `[OptionalSource]` handler, when the host composes it without
  `Billing`, then the host's build reports `ELMOD024`
  (`ARequiredSourceTheApplicationDoesNotCompose_IsReportedByTheHost`,
  `ARequiredSourceTheHostsOwnModuleReads_IsReportedByTheHost_WhenNotComposed`).
- Given a packaged module that references nothing of `Payroll` and reads `payroll.hourly_rates` outside an
  `[OptionalSource]` handler, when a host composes it without `Payroll`, so that no module the host knows owns the
  schema `payroll`, then the host's build reports `ELMOD027`, for a referenced module and for the host's own, in code and
  in a migration script (`ARelationInASchemaNoComposedModuleOwns_IsReportedByTheHost`,
  `ARelationInASchemaNoModuleOwns_IsReportedForTheHostsOwnModule`,
  `ARelationInASchemaNoComposedModuleOwns_InAMigrationScript_IsReportedByTheHost`); the module's own build reports nothing
  (`ReadingThePublishedSurface_OrNoRelationOfAnotherModule_IsAllowed`).
- Given the same read in a handler marked `[OptionalSource("Payroll")]`, when the host does not compose `Payroll`, then
  it builds (`AnUnknownSchemaReadUnderAnOptionalSourceTheApplicationDoesNotCompose_IsThatSourcesRead`); when every
  source the handler names is composed with a schema, then the read is still `ELMOD027`
  (`AnUnknownSchemaReadUnderAnOptionalSourceTheApplicationComposes_IsStillReported`).
- Given a read of `public`, `pg_catalog` or `information_schema`, or of `cron` declared with
  `[assembly: ExternalSchema("cron")]` on the host or on the reading module, when the host builds, then it builds
  (`ASharedOrDeclaredExternalSchema_IsNotReported`).
- Given a required source switched off by configuration, when the host starts, then it starts and the reader keeps
  reading the source's kept tables (`ReadDependencies_OrderTheModulesAndTheirStreams_AndDescribeTheComposition_ButNotTheSwitches`).

### Read an optional source (P1)

A composing module joins a module that some applications do not compose.

- Given a handler marked `[OptionalSource("Payroll")]` that reads `payroll.hourly_rates`, when the application does
  not compose `Payroll`, then the build succeeds, nothing is ordered by `Payroll`, and the handler answers the generic
  not-found without running (`AnOptionalSourceTheApplicationDoesNotCompose_IsNoError_AndOrdersNothing`,
  `OptionalSourceGateDecoratorTests.ASourceTheApplicationDoesNotCompose_AnswersNotFound_WithoutRunningTheHandler`,
  `StatisticsTests.WithoutPayrollComposed_EarningsAnswersNotFound_AndTheRequiredSourceStillAnswers`).
- Given the same handler, when `Payroll` is composed, then it runs
  (`OptionalSourceGateDecoratorTests.EveryNamedSourceComposed_RunsTheHandler`,
  `StatisticsTests.Earnings_JoinsBookedHoursWithPayrollsRates`); when `Payroll` is composed and switched off, then it
  keeps reading the rates `Payroll` kept (`StatisticsTests.WithPayrollSwitchedOff_EarningsKeepsReadingTheRatesPayrollKept`).
- Given no composition description, when the handler is called, then it answers not-found
  (`WithoutACompositionDescription_TheGateFailsClosed`).
- Given a migration script of the composing module that names `payroll.hourly_rates`, when it builds, then it reports
  `ELMOD022`; a script that names a required source builds
  (`AMigrationScriptNamingAnOptionalSource_IsReported_ARequiredSourceIsNot`,
  `StatisticsTests.HoursByPerson_ReadsTheModulesOwnViewOverTheRequiredSource`).
- Given `[OptionalSource]` on a type that is no handler, on a handler whose response cannot carry a failure, or naming
  its own module, when it builds, then it reports `ELMOD026` (`AnInvalidOptionalSource_IsReported`).

### Change a surface and find every reader (P1)

- Given a current PostgreSQL snapshot and a reader of `billing.invoices`, when the owner's migration drops the view, a
  column, or changes a column's type and `db snapshot` runs, then the reader's build fails
  (`SqlReadSurfaceDriftGeneratorTests.AChangeOfTheView_FailsTheReadersBuild`,
  `AChangeOfTheView_BreaksTheCSharpThatUsesARecordFromTheSchema`).
- Given a packaged reader whose project points `ElarionSqlSchemaSnapshot` at the application's snapshot, when the view
  changes, then the packaged reader's build fails (`APackagedReader_BuiltAgainstTheApplicationsSnapshot_FailsOnAChangeOfTheView`).
- Given a fixed-text statement over another module's surface that the snapshot does not describe, when the project
  builds, then it reports `ELSQL043`, and a statement over the module's own tables stays `ELSQL041`
  (`AnUndescribedStatement_OverAnotherModulesSurface_IsAnError_AndOtherwiseAWarning`,
  `ASnapshotWithoutStatements_OrAnUnreadableOne_FailsAReadOfAnotherModulesSurface`).
- Given a record from the schema over another module's surface and no snapshot, when the project builds, then it
  reports `ELSQL044` (`WithoutASnapshot_ARecordFromTheSchemaOverAnotherModulesSurface_IsAnError`); given no snapshot and
  only statements, then it warns `ELSQL045` once
  (`WithoutASnapshot_ReadsOfAnotherModulesSurface_WarnOnce_AndAProjectWithoutSurfacesBuildsQuietly`).
- Given a stale snapshot, when the project builds, then it warns `ELSQL027`
  (`AStaleSnapshot_StaysAWarning_ForAReadOfAnotherModulesSurface`); given `-p:ElarionSqlSnapshotBuild=true`, then
  `ELSQL043` and `ELSQL044` are the warnings `ELSQL041` and `ELSQL030` (`TheBuildDbSnapshotRunsOn_FallsBackToTheWarnings`).

### Change the composition between deployments (P2)

An operator deploys releases in which a module is absent, composed, switched off, removed and composed again.

- Given a stream no longer in the plan, when `db status` or `db migrate` runs, then it lists the stream as orphaned and
  does not fail, and when the module is composed again its stream resumes from its history
  (`StreamCompositionScenarios.AStreamNoLongerComposed_IsOrphaned_AndResumesFromItsHistoryWhenComposedAgain`,
  `StatusAndMigrate_ListAnOrphanedStream_WithoutFailing`, on SQLite and PostgreSQL).
- Given an orphaned stream, when `db drop-stream <schema>` runs outside Development without `--force`, then it refuses,
  and with `--force` it drops the stream; a stream of the plan is refused
  (`DropStream_NeedsForceOutsideDevelopment_ThenDropsTheOrphanedStream`,
  `DropStream_RefusesAComposedStream_AndASchemaWithoutHistory`).
- Given a database whose history is ahead of the plan, when `db migrate` runs, then it refuses before any step, unless
  `AheadOfPlan` is `Ignore` (`ADatabaseAheadOfThePlan_IsADowngrade_RefusedBeforeAnyStepRuns_UnlessIgnored`,
  `MigrationPlannerTests.ARecordedVersionAboveEveryStepOfThePlan_IsAhead`).
- Given a store per tenant, when `db status` and `db drop-stream` run, then each store reports and drops its own orphaned
  stream (`TenantStoreCommandTests.StatusReportsAnOrphanedStreamPerStoreAndDropStreamDropsItWhereverItIsRecorded`).

### Enforce module boundaries in PostgreSQL (P2)

- Given a PostgreSQL host with `EnforceModuleBoundaries()`, when `db migrate` runs, then every module with a schema has
  a role that owns its objects, every other role may read its surface, and a second run changes nothing
  (`PostgreSqlModuleBoundaryTests.Migrate_GivesEachModuleItsObjects_AndASecondRunChangesNothing`,
  `ModuleRolePlanTests`).
- Given that host, when a module's code reads another module's surface, then it succeeds; when it reads a private
  table, then the database refuses it with SQLSTATE 42501; when it calls the other module through its contract in the
  same transaction, then the callee writes its own tables and the caller is itself again afterwards
  (`AModule_ReadsAnotherModulesSurface_ButNotItsTables_AndACallIntoItWritesThem_InOneTransaction`,
  `StatisticsTests.TheDatabase_RefusesStatistics_ATableTimeTrackingKeepsPrivate`,
  `ModuleContractCallTests.ACallThroughTheContract_RunsAsTheCallee_AndTheCallerIsItselfAfterwards`).
- Given module code outside a transaction, when it runs a statement, then it runs under its module's role and the
  connection goes back to the pool as the login
  (`OutsideATransaction_ModuleCodeRunsUnderItsRole_AndTheConnectionGoesBackAsTheLogin`,
  `SqlSessionRoleTests.OutsideATransaction_TheSessionSetsTheRoleOnce_AndResetsItBeforeTheConnectionGoes`).
- Given code in no module and a superuser login, when it runs a statement inside or outside a transaction, then it
  runs under the application's role, reads the read surface and the application's schema, and a module's private table
  is refused with SQLSTATE 42501 (`CodeInNoModule_RunsAsTheApplicationsRole_EvenForASuperuserLogin`,
  `SqlSessionRoleTests.CodeInNoModule_RunsAsTheApplicationsRole_NeverAsTheLogin`).
- Given a one-shot session or transaction of a database handle, when module code runs a statement on it, then it runs
  under the module's role and the connection goes back as the login
  (`SqlSessionRoleTests.AOneShotSession_SwitchesLikeTheScopedSession_AndGoesBackAsTheLogin`,
  `SqlSessionRoleTests.AOneShotTransaction_TakesOnTheRoleWithSetLocal_AndTheCatalogsSessionSwitchesToo`).
- Given a code migration step that resolves its own session, when `db migrate` runs it, then the objects it creates
  are owned by its stream's role (`ACodeStepThatResolvesItsOwnSession_CreatesObjectsItsStreamsRoleOwns`,
  `ModuleCodeEntryTests.ACodeMigrationStep_AndASeed_RunAsTheirModuleCode_WhenTheHostTracksIt`).
- Given a stream handler of a module, when a caller reads the stream, then its startup and every step run under its
  module's role (`AStreamHandlerOfAModule_StartsAndReadsEveryStepAsItsRole`,
  `StreamHandlerRegistrationGeneratorTests.AStream_RunsAsItsModuleCode_JustInsideObservability_WhenTheHostTracksIt`).
- Given an actor, a connection or a connection observer of a module, when it runs, then it runs as its own module's
  code, not its caller's (`ModuleCodeEntryTests.AnActorsTurns_RunAsTheActorsModuleCode_NotAsTheFirstCallers`,
  `ModuleCodeEntryTests.AConnectionObserver_RunsAsItsOwnModuleCode_NotAsTheConnectionsHandler`,
  `ConnectionSocketEndpointTests.UnderModuleCodeTracking_TheConnectionRunsAsItsHandlersModule`).
- Given a nested unit of work of another module that rolls back, when the outer one continues, then it runs under its
  own role (`SqlSessionRoleTests.ANestedUnitOfWorkThatRollsBack_LeavesTheRoleToTheSavepoint`).
- Given a login without `CREATEROLE`, when `db migrate` runs, then it stops and says so
  (`Migrate_WithALoginThatMayNotCreateRoles_StopsAndSaysSo`); given an orphaned stream, when `db drop-stream` runs, then
  the module's role is dropped too (`DropStream_DropsTheModulesRole`).
- Given a SQLite host, when it calls `EnforceModuleBoundaries()`, then it throws
  (`SqlSessionRoleTests.EnforceModuleBoundaries_OnSqlite_Throws`).
- Given a host without `EnforceModuleBoundaries()`, when a contract is resolved or a statement runs, then it gets the
  implementation itself and sends no role statement
  (`ModuleContractCallTests.AHostThatDoesNotTrackModuleCode_GetsTheImplementationItself`,
  `SqlSessionRoleTests.WithoutRoles_TheSessionSendsNoRoleStatement`).
- Given a contract the generated forwarder cannot implement, when the module builds, then it warns `ELSG021` and
  registers the implementation as before
  (`ModuleContractCallGeneratorTests.AContractTheForwarderCannotImplement_IsReported_AndRegisteredAsBefore`).

### Close the edges ordinary code goes around (P2)

The boundary stops accidental coupling, not code that goes around the framework on purpose
([ADR-0181](../docs/decisions/0181-the-module-boundary-stops-accidental-coupling.md)).

- Given a module's `[Service]` that is a `BackgroundService` on a host that enforces module boundaries, when the host
  runs it, then its start, its loop, what the loop awaits, a `Task.Run` and a timer it starts, and its stop run as its
  module's code, and a lifecycle service's lifecycle calls too; a kernel hosted service runs as no module; a host that
  does not track module code gets the service itself; a failing loop still stops the host
  (`ModuleHostedServiceTests.AModulesBackgroundService_AndWhatItStarts_RunAsItsModuleCode_WhenTheHostTracksIt`,
  `AKernelHostedService_RunsAsNoModulesCode`, `AHostThatDoesNotTrackModuleCode_GetsTheHostedServiceItself`,
  `AFailingModuleLoop_StillStopsTheHost`,
  `ModuleServiceRegistrationGeneratorTests.GenerateServices_HostedSingleton_RegistersHostedServiceLookup`).
- Given that hosted service on PostgreSQL, when its loop and a timer it starts read the module's own table and another
  module's private table, then the first succeeds under the module's role and the second is refused with SQLSTATE 42501
  (`PostgreSqlModuleBoundaryTests.AModulesHostedService_ReadsItsOwnTables_ButNotAnotherModules_AndSoDoesATimerItStarts`).
- Given code of a module that opens a connection from a `DbDataSource`, constructs an `NpgsqlConnection`, or constructs
  an EF Core context or creates one from `IDbContextFactory<T>`, when it builds, then it warns `ELMOD028`; an injected
  context, code in no module, generated code and an `IDesignTimeDbContextFactory<T>` are not reported
  (`ModuleConnectionAnalyzerTests`).
- Given a host that enforces module boundaries and logs in as a superuser, when it starts, then it logs the warning
  `ModuleBoundaryLoginSkipsRoles`; with a login that is neither a superuser nor `BYPASSRLS`, it logs none, and with a
  `BYPASSRLS` login it warns again (`PostgreSqlModuleBoundaryTests.ASuperuserLogin_IsWarnedAtStartup`,
  `ALoginWithoutSuperuserOrBypassRls_IsNotWarned_AndOneWithBypassRlsIs`).
- Given `SECURITY DEFINER` in a module's migration script, when the module builds, then it warns `ELMOD029`; the same
  words in a comment, a string literal, a script of no module or a `.sql` file that is no migration script are not
  reported, nor are `SECURITY INVOKER` and a role named `definer`
  (`ModuleReadSurfaceGeneratorTests.SecurityDefinerInAModulesMigrationScript_IsWarned`,
  `SecurityInvoker_AndAStringOrARoleNamedDefiner_AreNotWarned`).

### See it in a sample (P3)

- Given the TimeTracking sample, when it runs, then a `Statistics` module reports over TimeTracking's read surface and
  Payroll's optional one, its stream runs after both, and the host enforces the module boundaries
  (`StatisticsTests.StatisticsMigrationStream_RunsAfterTheStreamsOfTheModulesItReads`,
  `HoursByProject_ReadsTimeTrackingsSurface`, `ModuleCompositionTests.TheModulesStartInDependencyOrder`).

## Requirements

- **FR-001**: A module MUST be able to publish relations of its own schema as its read surface with
  `[ReadSurface("schema.name", …)]` on its `[AppModule]` class or on its contract assembly.
- **FR-002**: A read of a relation of another module's schema that the owner does not publish MUST be a build error
  (`ELMOD020` where the reader's build sees the owner's surface, `ELMOD025` in the host's build otherwise).
- **FR-003**: A write (`INSERT INTO`, `UPDATE`, `DELETE FROM`, `MERGE INTO`, `TRUNCATE`) of a relation of another
  module's schema MUST be a build error (`ELMOD021`), published or not.
- **FR-004**: An invalid `[ReadSurface]` MUST be a build error (`ELMOD023`).
- **FR-005**: A read surface MUST NOT need a version: the framework MUST check every reader of a changed surface in the
  application's build rather than keep parallel shapes.
- **FR-006**: A read surface MUST NOT carry authorization of its own; the reading handler's own permission guards the
  call.
- **FR-007**: The build MUST derive a module's read dependencies from the schema-qualified names its SQL text and its
  `[SqlRecord]` tables name, and MUST NOT require an attribute that declares them.
- **FR-008**: Read dependencies MUST order the modules and their migration streams, and MUST NOT make a module depend on
  another module's switch.
- **FR-009**: The composition description and the composition document MUST list each module's required reads,
  optional reads and read surface (`reads`, `optionalReads`, `readSurface`).
- **FR-010**: A module's reads, surface and optional sources MUST be recorded in its assembly's manifest so the host's
  build checks what the module's own build could not.
- **FR-011**: A host that composes a module reading a module it does not compose, outside an `[OptionalSource]` handler
  naming it, MUST fail to build (`ELMOD024`).
- **FR-034**: A host that composes a module naming a relation in a schema that no module the host composes or
  references owns MUST fail to build (`ELMOD027`), unless the schema is `public` or a system schema, is declared with
  `[assembly: ExternalSchema]` on the host or a referenced assembly, or the name is read in the code of an
  `[OptionalSource]` handler one of whose sources is not composed.
- **FR-035**: The scan MUST NOT read a `FROM` inside a function call's parentheses, nor a C# string that does not start
  like SQL text, as a relation.
- **FR-040**: With a PostgreSQL schema snapshot, the scan MUST resolve a relation named without a schema as the
  application's connection resolves it: along a search path the same text sets, else in the snapshot's application
  schema, else in the one schema of the snapshot that holds it; a name it resolves to another module's relation MUST be
  checked as the qualified name is (FR-002, FR-003, FR-014) and recorded with its schema (FR-010).
- **FR-041**: A name without a schema that several schemas of the snapshot hold, one of them another module's, MUST be
  warned (`ELMOD030`), stay a warning under `TreatWarningsAsErrors`, and be attributed to no module.
- **FR-042**: `COPY name FROM` MUST count as a write and `COPY name TO` as a read of the relation, a trigger created,
  dropped or altered on a relation as a write of it, and a function or `DO` body written as a string literal MUST be
  scanned like a dollar-quoted one.
- **FR-043**: The scan MUST NOT report a name the code completes at run time (next to an interpolated or concatenated
  value or a format placeholder, or before a dot that leads nowhere) as the part the text holds.
- **FR-012**: A cycle of read dependencies MUST be reported as `ELMOD009`.
- **FR-013**: A handler marked `[OptionalSource("Name")]` MUST answer the generic not-found without running while the
  application does not compose the named module, MUST run while it is composed, switched off or not, and MUST fail
  closed without a composition description.
- **FR-014**: A migration script of a module that names a relation of an optional source MUST be a build error
  (`ELMOD022`); a script that names a required source MUST build.
- **FR-015**: An invalid `[OptionalSource]` MUST be a build error (`ELMOD026`).
- **FR-016**: A change of a read surface that breaks a reader's statement or record MUST fail the reader's build when the
  schema snapshot is current.
- **FR-017**: A fixed-text statement reading another module's surface that the snapshot does not describe MUST be an
  error (`ELSQL043`), and a record over another module's surface without a readable snapshot, or from the schema without
  any, MUST be an error (`ELSQL044`).
- **FR-018**: A project without a snapshot that reads another module's surface MUST be warned once (`ELSQL045`).
- **FR-019**: A stale snapshot MUST stay a warning, and `-p:ElarionSqlSnapshotBuild=true` MUST turn `ELSQL043` and
  `ELSQL044` into warnings, so that the build `db snapshot` runs on succeeds.
- **FR-020**: A switched-off module MUST keep running its migration stream and keep its data.
- **FR-021**: `db status` and `db migrate` MUST report a stream no longer in the plan as orphaned without failing, and a
  module composed again MUST resume from its recorded history.
- **FR-022**: `db drop-stream <schema>` MUST drop an orphaned stream, MUST refuse a stream of the plan, and MUST refuse
  outside Development without `--force`.
- **FR-023**: A database whose history is ahead of the plan MUST be refused before any step runs, unless the
  application sets `AheadOfPlan` to `Ignore`.
- **FR-024**: The database commands of this spec MUST take `--tenant`, `--all-tenants` and `--catalog` on a store per
  tenant.
- **FR-025**: `EnforceModuleBoundaries()` MUST be opt-in, and a host without it MUST behave as before.
- **FR-026**: Under `EnforceModuleBoundaries()`, `db migrate` MUST give every module with a schema a role that owns its
  objects and may read only the other modules' read surfaces, idempotently on every run, and MUST stop with a message
  when the login may not create roles.
- **FR-027**: Under `EnforceModuleBoundaries()`, a handler, a stream handler (its startup and every step), an event
  consumer, a scheduled job, an actor (activation, turns, deactivation), a connection and its observers, a code
  migration step and a seed, and a call through a module contract implemented by a module's `[Service]` MUST run their
  statements under their module's role, and the caller MUST be its own module again after a contract call.
- **FR-028**: A contract the generated forwarder cannot implement MUST be warned (`ELSG021`).
- **FR-029**: `db drop-stream` MUST drop the module's role under `EnforceModuleBoundaries()`.
- **FR-030**: `EnforceModuleBoundaries()` MUST throw on a host that names SQLite.
- **FR-032**: Under `EnforceModuleBoundaries()`, a statement of code in no module MUST run under the application's role,
  taken on explicitly, so that it reads the read surfaces and the application's schema and never a module's private
  table, whatever privileges the login holds.
- **FR-033**: Under `EnforceModuleBoundaries()`, a one-shot session or transaction opened from a database handle the
  framework registers (`ISqlDatabase`, `ISqlCatalogDatabase`, a tenant store's) MUST switch roles like the scoped
  session, and MUST go back to the pool as the login.
- **FR-031**: The TimeTracking sample MUST show a composing module over a required and an optional source on a host
  that enforces module boundaries.
- **FR-036**: Under `EnforceModuleBoundaries()`, a module's `[Service]` that is an `IHostedService` or a
  `BackgroundService` MUST run as its module's code from its start to its stop, including the work it starts, and a
  `BackgroundService` MUST stay one to the host.
- **FR-037**: Code of a module that opens a connection past the SQL session (`OpenConnection`, `OpenConnectionAsync`,
  `CreateConnection`, `CreateCommand` or `CreateBatch` on a `DbDataSource`, `new NpgsqlConnection`, an EF Core context
  constructed or created from `IDbContextFactory<T>`) MUST be warned (`ELMOD028`), and the warning MUST stay one under
  `TreatWarningsAsErrors`; code in no module, generated code and an `IDesignTimeDbContextFactory<T>` MUST NOT be.
- **FR-038**: Under `EnforceModuleBoundaries()`, a host whose login is a superuser or has `BYPASSRLS` MUST log a warning
  at startup that names the fix, in every environment, and MUST NOT hold up or refuse its start.
- **FR-039**: `SECURITY DEFINER` in a module's migration script, outside comments and string literals, MUST be warned
  (`ELMOD029`), and the warning MUST stay one under `TreatWarningsAsErrors`.

## Success criteria

- **SC-001**: A report that joins two modules' data is one statement in one transaction, without a contract call per
  row and without a copy of the data.
- **SC-002**: A module author can change any relation outside its read surface without breaking another module.
- **SC-003**: A change of a read surface that breaks a reader is found before the change merges.
- **SC-004**: A module removed from an application and composed again later finds its data as it left it.
- **SC-005**: On PostgreSQL, no module reads another module's private data through the SQL session, whatever text its
  statements are built from; a module whose code goes around the session is told so by its build.

## Out of scope

- The nullability of a view's columns in the drift check: PostgreSQL keeps none. Built after this spec by
  [ADR-0178](../docs/decisions/0178-a-view-columns-nullability-is-derived-from-its-plan.md), which derives it from the
  view's plan, and extended to subqueries and unions by
  [ADR-0183](../docs/decisions/0183-a-view-columns-nullability-follows-subqueries-and-unions.md)
  (`PostgreSqlViewNullabilityTests`, `PostgreSqlPlanNullabilityTests`); no requirement of this spec changes.
- A login or a connection pool per module.
- Row-level authorization on a read surface.
- Versioned read surfaces.
- Enforcement on SQLite, which has no roles.
- Code that goes around the framework on purpose
  ([ADR-0181](../docs/decisions/0181-the-module-boundary-stops-accidental-coupling.md)): a hosted service the host
  registers by hand or a thread of a module's own, which enters its module by hand; a connection opened straight from the
  data source and an EF Core context not enlisted in the session, which take on no role and are warned at build time
  (`ELMOD028`); a custom `AddElarionSqlDatabase<TDatabase>` handle's one-shot session; a `SECURITY DEFINER` routine,
  warned in a module's migration script (`ELMOD029`).
- Materialized views as framework machinery: a scheduled job that refreshes one is a recipe.

## Decisions

- [ADR-0171](../docs/decisions/0171-modules-read-each-other-through-read-surfaces.md): modules read each other through
  read surfaces.
- [ADR-0172](../docs/decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md): module boundaries are
  enforced by a role per module.
- [ADR-0181](../docs/decisions/0181-the-module-boundary-stops-accidental-coupling.md): the module boundary stops
  accidental coupling; hosted services, `ELMOD028`, the login check, `ELMOD029`.
- [ADR-0143](../docs/decisions/0143-module-migration-streams.md) and
  [ADR-0140](../docs/decisions/0140-the-module-model.md): module migration streams and the module model.
