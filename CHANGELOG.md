# Changelog

All notable changes to Elarion are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). Before 1.0 any release may break: a better design
wins over compatibility, and an entry says what went and what to write instead (ADR-0307). Move all Elarion packages of an
application to one version together.

## [Unreleased]

## [0.7.0] - 2027-01-01

### Changed
- **Breaking: the EF Core packages need EF Core 11, and everything on PostgreSQL needs Npgsql 11** (`Elarion.EntityFrameworkCore`,
  `Elarion.EntityFrameworkCore.BulkOperations`, `Elarion.Sql.PostgreSql` and every package on it). Raise the application's own pins
  of EF Core (also `Microsoft.AspNetCore.Identity.EntityFrameworkCore`) to 11.0.1, and of `Npgsql` and
  `Npgsql.EntityFrameworkCore.PostgreSQL` to 11.0.0, in the same change. An application that uses neither EF Core nor Npgsql types itself
  has nothing else to do. Otherwise read the breaking changes of
  [EF Core 11](https://learn.microsoft.com/ef/core/what-is-new/ef-core-11.0/breaking-changes),
  [Npgsql 11](https://www.npgsql.org/doc/release-notes/11.0.html) and
  [its EF Core provider](https://www.npgsql.org/efcore/release-notes/11.0.html); these are the likely ones:
  - A serialization failure or a deadlock in `SaveChangesAsync` is a `DbUpdateConcurrencyException` around the `PostgresException` now, and
    no longer an `InvalidOperationException`. Elarion answers it as before; a `catch` of your own may have to change.
  - `Database.MigrateAsync()` throws when the assembly has no migrations.
  - `Npgsql.DependencyInjection` is part of `Npgsql`: remove the reference. Remove `Multiplexing` from connection strings.
- **The other dependencies are at their latest stable versions**: the .NET 11 packages at 11.0.1, `Microsoft.Extensions.Resilience` and
  `Microsoft.Extensions.TimeProvider.Testing` 11.1.0 (Polly 8.7.0), `Microsoft.Copilot.SDK` 2.0.16, `ModelContextProtocol` 2.5.0 (which brings
  `Microsoft.Extensions.AI.Abstractions` 11.1.0), `Microsoft.OpenApi` 3.11.1, OpenFeature 2.14.2, `Azure.Storage.Blobs` 12.30.2 and
  Testcontainers 4.17.0. `Microsoft.Copilot.SDK` is pinned exactly, so an application that references it must move to the same version. See
  [Versions an application pins](https://elarion.wimmesberger.dev/docs/reference/packages#versions-an-application-pins).
- **The npm packages are built with TypeScript 7 and tested with jsdom 31 and Vite 8.4**, and the templates `elarion-module` and
  `elarion-ui-package` start with TypeScript 7. Their peer ranges are unchanged.
- **The samples and the tutorial run on Aspire 17.** An app host names a project with `AddDotnetProject("api", "../Billing.Api/Billing.Api.csproj")`
  from `Aspire.Hosting.Dotnet` instead of `AddProject<Projects.Billing_Api>`, without `Aspire.AppHost.Sdk`, and needs the
  [Aspire CLI](https://aspire.dev/get-started/install-cli/) on the machine.

## [0.6.0] - 2027-01-01

**An application on 0.5.2 upgrades in one change.** Follow
[Upgrading from 0.5.2](https://elarion.wimmesberger.dev/docs/getting-started/upgrading-from-0-5-2), which has the steps in order and starts
with what changes without an error. The packages need .NET 11 and PostgreSQL 16 or later. 0.5.2 and this release cannot run on one database at
the same time: stop every node of the old version first, and take a backup.

**EF Core is an adapter of the SQL session now**, with a closed list of features (spec 0152, ADR-0303). Put each context on the session with
`UseDbContext` before anything else: a context left on `AddDbContext` compiles with the new calls and loses rows and events without an error.
[Moving from EF Core](https://elarion.wimmesberger.dev/docs/capabilities/moving-from-ef-core) has the details.

### Added
- **A database that only EF Core migrated is taken over by the baseline script** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  `Elarion.Sql.Sqlite`, spec 0012, ADR-0330). An application that calls `Database.MigrateAsync()` leaves EF Core's migrations in one
  release. `db dump` starts the script with the ids of the EF Core migrations it stands for (`-- elarion: ef-migration {id}`). A
  database without a migration history whose `__EFMigrationsHistory` lists exactly these is recorded as being at the script's
  version; one that lacks an id or has another is refused by name before any step runs. Before, it failed with "already exists". A
  script written earlier has no ids: write it again with `db dump`, or add the lines. A migration provider of your own implements
  `IMigrationSession.FindEntityFrameworkMigrationsAsync`. See
  [A database that only EF Core migrated](https://elarion.wimmesberger.dev/docs/capabilities/migrations#a-database-that-only-ef-core-migrated).
- **The tenant of a request, and people who run the whole application** (`Elarion.Tenancy`, `Elarion.Tenancy.AspNetCore`, ADR-0327). Accounts are in the
  tenants' stores, so a request says which one it is for before anybody is signed in:
  `services.AddElarionTenantOfRequest(TenantOfRequest.Subdomain("example.com"))` and `app.UseElarionTenants()`, or a route value, a header or a function of
  yours. A sign-in is worth something in the tenant it was made in only. Whoever holds `TenancyPermissions.WholeApplication` and is in no tenant works in the
  application's own store, or in the tenant the request names. See
  [Multi-tenancy](https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy#the-tenant-of-a-request).
- **A page to manage the tenants** (`Elarion.Tenancy`, ADR-0327). The [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules)
  `Tenants` lists the tenants, creates, suspends and activates one, and migrates its store. Name it with `[assembly: OptInModules("Tenants")]`, grant
  `ElarionPermissionSets.Tenants.Read` or `Operate` beside `TenancyPermissions.WholeApplication`, and mount the page of the UI package
  `@swimmesberger/elarion-tenancy` with `...tenants(rootRoute)`. See
  [Manage the tenants](https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy#manage-the-tenants).
- **A backup of everything in SQLite as one archive** (`Elarion.Sql.Sqlite`, ADR-0327). `dotnet run -- backup create <file>` copies the application's
  database, and with a store per tenant the file of every tenant, into one tar archive while the application goes on; `backup restore <file>` puts them back, or
  one tenant with `--store acme`. `ISqliteBackup` writes the same archive from a job. See
  [Back up](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores#8-back-up).
- **Agents that act for themselves** (`Elarion.Agents`, `Elarion.Abstractions`, spec 0167, ADR-0328). An independent agent is a service
  account that refuses app passwords, with instructions that an administrator writes and changes while the application runs. What it may do is
  what the account may do. Turn them on with `UseAgents(agents => agents.IndependentAgents(independent => independent.Module("Inbox")
  .Occasion("inbox.mailArrived", "A customer's mail arrived", "inbox.get")))`, and tell them from a handler with
  `IAgentOccasions.AnnounceAsync("inbox.mailArrived", key, text)`, which commits with the handler: each agent whose account holds the
  permission of the occasion gets a task. A task is never repeated once it began a command, records each operation it called, and ends with `AgentTaskEnded`.
  `IndependentAgents` sets the instructions and turns an agent on and off, runs it once, and gives it a schedule (`new AgentSchedule("0 8 * * *",
  "Europe/Vienna")`, five fields, at least 15 minutes between two times), `ICurrentUser.GetAgentTaskId()` tells a handler that an agent calls,
  and `Agents:IndependentAgents:Enabled=false` keeps all of them off. An agent never gets a task from what follows from its own work, also
  through events, jobs and workflows. `Limits(new IndependentAgentLimits { … })` changes how many tasks it starts a day (100) and for one key
  (10), and what a task may use (500,000 tokens, 15 minutes); a task expires after three days without a start and is deleted 30 days after its
  end. With a store per tenant an account is an agent of each store that has instructions for it, and only code and people who work for the
  whole application give it the first ones there (ADR-0329). PostgreSQL only.
- **Operations to set up agents that act for themselves and to see what they do** (`Elarion.Agents`, spec 0167). The
  [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules) `IndependentAgents` lists the agents with what they
  hear and may do, writes their instructions (`Preview` answers the next times of a schedule and writes nothing), turns them on and off, runs
  them once, and lists, shows, cancels and repeats their tasks. Name it with `[assembly: OptInModules("IndependentAgents")]` and grant
  `ElarionPermissionSets.IndependentAgents.Read` or `Operate`. What an agent reports needs `independentAgents.tasks.readReport`, which only
  `Operate` holds, because a report can repeat what the agent read. An agent of the signed-in user can have `independentAgents.tasks.list` as
  a tool; no agent gets the others. `IndependentAgents.RepeatTaskAsync` does the same from code.
- **A page for the agents that act for themselves** (`Elarion.Agents`, spec 0167). The UI package `@swimmesberger/elarion-independent-agents`
  shows the agents with their instructions, what wakes them, and each task with what it called and changed. Mount it with
  `...independentAgents(rootRoute)` beside the page of the service accounts; the two link each other. See
  [Independent agents](https://elarion.wimmesberger.dev/docs/capabilities/independent-agents) and the sample `samples/Inbox`.
- **`IScopeStore.CallerWorksForAllStores`** (`Elarion.Abstractions`, `Elarion.Tenancy`, ADR-0329) says whether a caller works for the whole
  application, also in a tenant they named with the request, where they have the tenant's claim like its own people. It is for a decision
  about something all stores share. An `IScopeStore` of your own answers `false` until it implements it.
- **Operations and a page to manage service accounts** (`Elarion.AppPasswords`, spec 0168, ADR-0329). The
  [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules) `AppPasswords` lists the service accounts, makes one,
  gives and takes rights, disables, enables and deletes. Name it with `[assembly: OptInModules("AppPasswords")]` and grant
  `ElarionPermissionSets.AppPasswords.Read` or `Operate`. Nobody gives an account a permission or a role that they do not hold themselves, and
  `serviceAccounts.get` says what an account may do and why. Mount the page of the UI package `@swimmesberger/elarion-app-passwords` with
  `...serviceAccounts(rootRoute)`. `ServiceAccount.Version` and an overload of `IServiceAccounts.UpdateAsync` refuse a
  change that is based on an older account (`service_account.changed`); migration 6 of the stream `Elarion.AppPasswords` adds the column. See
  [Operating service accounts](https://elarion.wimmesberger.dev/docs/capabilities/operating-service-accounts).
- **A service account holds permissions of its own and can refuse app passwords** (`Elarion.AppPasswords`,
  `Elarion.AppPasswords.AspNetCore`, spec 0167, ADR-0328). `ServiceAccountDetails.Permissions` gives one account what it may do, beside its
  roles and without a role in code. `AllowsAppPasswords = false` makes an account that gets no app passwords
  (`service_account.app_passwords_refused`); one it still owns is no longer accepted. A permission it loses ends what it has open, as a role
  does. `IServiceAccountPrincipals` makes its principal for the schemes and for code that acts as an account, and an `IServiceAccountClaims`
  adds claims of the application. Migration 5 of the stream `Elarion.AppPasswords` adds two columns; the accounts you have stay as they are.
  See [Service accounts](https://elarion.wimmesberger.dev/docs/capabilities/app-passwords#service-accounts).
- **Search over an application's records** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, `Elarion.Abstractions`, spec 0166, ADR-0319).
  `db.SearchPageAsync` finds records by parts of what a person typed: `mueller` finds "Müller Straßenbau GmbH", and so do `strassenb` and
  the end of its number. It runs the statement you write, with its joins, and its permission rule, over a stored text column of the
  record's table, and answers a `SearchPage<T>`, a page with its total. `AddElarionPostgreSqlSearch()` registers the function
  `elarion_search_text` that a migration of yours uses for the column. It needs no extension. With `pg_trgm` a larger table gets an index, and
  `SqlSearchOptions.SimilarWords` answers records that resemble a mistyped word and says so in `Similar`. PostgreSQL only. The new page also has
  a recipe for search in texts, by words and by meaning, and shows how several modules answer one search field. See [Search](https://elarion.wimmesberger.dev/docs/capabilities/search).
- **A search field's hits in the browser** (`@swimmesberger/elarion-ui-headless`, `@swimmesberger/elarion-ui`, spec 0166).
  `matchedParts(text, typed)` answers which parts of a text a search matched, as text and never as markup. `list.page.similar` tells whether
  a page holds similar hits only, and `ComboboxField` says so above its options. A `PageView` you build yourself needs the member `similar`.
- **Vector columns in SQL records** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, spec 0166, ADR-0319). `[SqlColumn(TypeName = "vector")]` or
  `"halfvec"` on a `float[]` property maps a column of pgvector in every generated statement, the copy included, and a record from the schema
  gets the property by itself. No package and no setting is needed; a data source you build yourself calls `EnableVectors()`. Another property
  type is the new error `ELSQL081`. See
  [Types only PostgreSQL has](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#types-only-postgresql-has).
- **A migration stream that runs before every other one** (`Elarion.Sql`, ADR-0319): `MigrationStream.RunsFirst`, for what the
  migrations of any module may use.
- **A page follows a client event with one hook** (`@swimmesberger/elarion-ui-headless`, spec 0165). `useFollow(topic, …)` reads again
  what a page shows when an event says that it changed, once for the events of half a second, and at once after a reconnect. The pages of
  the Jobs and Devices modules use it; an open job is read up to half a second later than before. See
  [Following a client event](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages#following-a-client-event).
- **A page changes every record of a filter with one hook** (`@swimmesberger/elarion-ui-headless`, spec 0165). `useChangeMany` counts
  first, asks with the number, changes after a yes, and goes on where more records match than one call changes. The question learns
  whether it is about a single record (`isOne`). `formatTimeSpan` writes the text of a .NET `TimeSpan` in the reader's language. See
  [A change of every record of a filter](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages#a-change-of-every-record-of-a-filter).
- **`RefreshButton` and `JsonBlock`** (`@swimmesberger/elarion-ui`), and `shorten` and `traceTime` (`@swimmesberger/elarion-ui-headless`),
  which the pages of the modules had each written for themselves. The labels `jobs.refresh`, `devices.refresh`, `deviceUpdates.refresh`
  and `auditTrail.refresh` are gone: an application that replaced one replaces `elarion.action.refresh`.
- **A list keeps to the filter of the page's address** with `useListFilter(list, "filter", filter)`
  (`@swimmesberger/elarion-ui-headless`), so a link to what somebody found can be sent and the browser's back button works.
- **An operator sees why a workflow run does not go on, and lets it go on** (`Elarion.Workflows`, `Elarion.Abstractions`, spec 0165).
  The module `Workflows` has new operations. `workflows.list` answers the application's workflows with their signals and the form of the
  signals' values, their schedule, and how many runs are open, in trouble, stalled and failed. `workflows.runs.retry` lets a failed or
  cancelled run, or an open one whose last advance failed, go on from its record: no step that succeeded runs again.
  `workflows.runs.retryMany`, `acceptChangeMany` and `cancelMany` change every run of a filter, at most 1,000 per call, and count first
  with `countOnly`. `retry`, `retryFrom` and `acceptChange` take `preview` and name the steps that would run again. `workflows.runs.list`
  also filters by trouble, by start and end time and by trace, and `workflows.runs.get` answers the run's trace, the job of each step, the
  signals the run keeps, and what accepting a change repeats. A stalled run whose input this build cannot read has no change to
  accept and is refused with `workflows.nothing_to_accept`. An unreadable signal value is refused with the members that are wrong. A
  role that holds `workflows:read` or `workflows:operate` has the new permissions. The module's page is the UI package
  `@swimmesberger/elarion-workflows` inside the NuGet package: mount it with `...workflows(rootRoute)`. It shows the workflows, their runs
  and each run with its steps, and what a repair repeats before it is applied. See
  [Operating workflows](https://elarion.wimmesberger.dev/docs/capabilities/operating-workflows).
- **Settings can be operated** (`Elarion.Settings`, spec 0163, ADR-0317). The new
  [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules) `Settings` has the operations `settings.list`,
  `settings.set` and `settings.reset`: a person sees every setting the application's modules declare, with its limits, the value in force
  and where it comes from, and changes one. A change names the version it saw, keeps the limits and leaves an audit record. A secret can be
  replaced and is in no answer, a pinned setting is shown and refused, and so is one with `OperatorEditable = false`. Name the module with
  `[assembly: OptInModules("Settings")]`, which also keeps the settings in the host's database, and grant
  `ElarionPermissionSets.Settings.Read` or `Operate`. Its page is the UI package `@swimmesberger/elarion-settings` inside the NuGet
  package: mount it with `...settings(rootRoute)`. Operations and forms of your own that only list or store settings can go. `SettingSource` is
  written by its name in JSON; a contract of your own that holds one had its number. See
  [Operating settings](https://elarion.wimmesberger.dev/docs/capabilities/operating-settings).
- **A form for a value the server describes** (`@swimmesberger/elarion-ui-headless`, `@swimmesberger/elarion-ui`, spec 0163).
  `ValueFormField` renders the control for an `Elarion.Fields.ValueField`: a number with its limits, a choice, a date, a length of time,
  the members of a record, or JSON. `valueFieldSchema` checks the value before it is sent, and `valueToSend`, `valueLimits` and
  `formatValue` serve a page of your own. `useCommandForm` takes a `schema` and `toParams`, for a form that holds other values than its
  request. `parseTimeSpan` reads the text of a `TimeSpan`, and the context of a search provider has the shell's `labels`. See
  [A value described by the server](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages#a-value-described-by-the-server).
- **A setting states its limits, and describes itself for a form** (`Elarion.Abstractions`, `Elarion`, `Elarion.Settings`, spec 0163).
  `[Range(0, 20)]` and the other validation attributes on a `[Setting]` property, and on the members of a record value, are checked by every
  write (see Changed). `SettingDescription` has a `Field` (`Elarion.Fields.ValueField`: the kind of the value, its limits, its choices and
  a record's members), `Module`, `ChangedAt`, `ConfigurationKey`, `EnvironmentVariable` and `IsOutOfLimits`. New are
  `ISettingsManager.SetJsonAsync`, for a caller that knows a setting by its key, `CheckAsync`, and `[Setting(OperatorEditable = false)]`
  for a setting that only its module's own operation changes. A write inside an audited operation adds its change to the operation's
  record; a secret's says that it was set, replaced or removed, and holds no value. See
  [Limits](https://elarion.wimmesberger.dev/docs/concepts/settings#limits).
- **The audit trail can be read** (`Elarion.Auditing`, `Elarion.Abstractions`, spec 0164, ADR-0318). The new
  [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules) `AuditTrail` has the operations
  `auditTrail.list`, `get` and `status`, which find the entries of a record, a person, a time or a trace, show the changed values and say
  whether an entry's seal holds, and the route `GET /audit-trail/export`, which answers a time as a CSV file. Its page is the UI package
  `@swimmesberger/elarion-audit-trail` inside the NuGet package: mount it with `...auditTrail(rootRoute)`. Name the module with
  `[assembly: OptInModules("AuditTrail")]` and grant `ElarionPermissionSets.AuditTrail.Read` or `Operate`. Each read leaves an entry of its
  own, and where one instance serves several tenants a caller reads the trail of the tenant they work in. `IAuditTrailReader` gives the entries to
  a history view of your own, in every host with the trail. An application that reads `elarion_audit_log` with a statement of its own should move to it: the columns are no
  contract. A host with an `IAuditTrail` of its own registers a reader of its own, or does not name the module. `AuditOutcome` and
  `AuditChangeKind` are written by their names in JSON; a contract of your own that holds one had its number. See
  [Reading the audit trail](https://elarion.wimmesberger.dev/docs/capabilities/reading-the-audit-trail).
- **Pages of modules lead to each other** (`@swimmesberger/elarion-ui-headless`, `@swimmesberger/elarion-ui`,
  `@swimmesberger/elarion-client-generator`, spec 0164, ADR-0317). A module says with `shellRecordPages` which page shows a record of its
  resource, and `RecordLink` renders the link on any other module's page; `shellRelatedLinks` and `RelatedLinks` do the same for what else
  exists about a record or a trace. `useShellSearch(text)` asks the search providers of all modules, and the Jobs, Devices and
  DeviceUpdates packages find their records by exact ids. `operationsSection` is the navigation section of the operator modules and
  `navigationTree` groups the items by section. The generator writes `create<Module>Client(transport)` beside the hook, and for a module
  with HTTP endpoints `use<Module>HttpClient()`; `transport.httpUrl` of the shell says where they are when that is not beside `/rpc`.
  `useList` takes `requeryOnFocus: false`, and `wallTimeToInstant` and `instantToWallTime` serve a `datetime-local` input. See
  [Links from record to record](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages#links-from-record-to-record).
- **Stored work a build cannot read waits for one that can** (`Elarion.Queues`, `Elarion.Jobs`, `Elarion.Journals`,
  `Elarion.Messaging.Journals`, `Elarion.DurableObjects`, spec 0161, ADR-0315). After a deployment that changed a type, or one that was
  taken back, a build may meet a message, a job, an integration event or a journal entry with a value or a type it does not know. It used
  to fail there: a job at once, a message after its attempts. Now it waits, no attempt is used up, and the rest of its batch goes on. After
  an hour it is dead with `queue.unreadable`, and an operator can send it again. `MessageInfo.UnreadableSince` says since when it waits. The
  alarm of a durable object whose state cannot be read waits the same way. The migration stream `Elarion.Queues` has a step more. See
  [A message this build cannot read](https://elarion.wimmesberger.dev/docs/capabilities/queues#a-message-this-build-cannot-read).
- **`UnreadablePayloadException`** (`Elarion.Abstractions`, namespace `Elarion.Abstractions.Serialization`, ADR-0315) says of a stored payload
  that cannot be read which type and which member it was, and has nothing of the payload.
- **A host states a use the build does not see** (`Elarion.Abstractions`, spec 0155, ADR-0306).
  `elarion.DeclareUse(ElarionCapability.Jobs)` in `builder.AddElarion(…)` registers the store of a referenced package for a minimal API,
  a middleware or a service asked for by name. `[UsesCapability(ElarionCapability.Jobs)]` on a contract says that a type that injects
  it uses the capability, so a package of your own registers its default the same way (`IElarionBuilder.Uses`). See
  [What a reference does, and what a use does](https://elarion.wimmesberger.dev/docs/capabilities/hosting#what-a-reference-does-and-what-a-use-does).
- **What the packages needed of each other's internals is public** (ADR-0305), so a package of your own can build the same.
  `AddElarionInMemoryIdempotencyStore()` (`Elarion`) registers the in-memory idempotency store by itself;
  `IDeviceLinks.CanServeAsync` (`Elarion.Devices`) says whether this node may serve a device, which a transport of your own asks before
  it accepts a link; `TcpStreamConnection.RunAsync` (`Elarion.Connections`) runs a TCP connection over any stream;
  `IJobContext.CommandType` and `ScheduledInEveryStore` say what the current job is. Members that only framework packages and generated code
  need are hidden from the editor's list.
- **`db dump --adopted`** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, `Elarion.Sql.Sqlite`, spec 0152, ADR-0303) writes the baseline
  script of an application whose own steps created a table that a store's stream takes over today: the settings or the accounts that EF
  Core migrations made. On such an application a new database failed with "already exists", and so did a baseline script that `db dump`
  wrote. The new script leaves those tables out and adds the application's own columns to them. Steps that use `elarion_search_text`
  run there too. See [Tables a store took over](https://elarion.wimmesberger.dev/docs/reference/commands#tables-a-store-took-over).
- **`IRoleLease.HoldEnded`: a worker learns that its role ended while it waits** (`Elarion.Abstractions`,
  `Elarion.Sql.PostgreSql`, spec 0157, ADR-0310). A `CancellationToken` of the current hold. It fires when `IsHeld` turns
  false, by default 5 seconds before another node can take the role, also while the database does not answer; a renewal does not fire
  it. Link it with the stopping token of each cycle, so a call that hangs does not keep the one connection to a vendor open past the
  role. See [Gate every cycle](https://elarion.wimmesberger.dev/docs/capabilities/coordination#gate-every-cycle). An `IRoleLease` of your
  own, such as a fake in a test, has to add the member.
- **The method of a node timer takes services as parameters** (`Elarion.Abstractions`, `Elarion.Generators`, spec 0069, ADR-0324).
  `[NodeTimer("5m")] RefreshAsync([FromServices] IPriceLists lists, CancellationToken ct)` gets them from the scope of the run, so a singleton
  that keeps a list in memory loads it through a scoped service. `[FromKeyedServices]` asks by a key. A singleton that is registered only
  under its interfaces is `ELJOB011`, because the timer would run on another instance; add `AsSelf = true`. See
  [Node timers](https://elarion.wimmesberger.dev/docs/capabilities/schedules-and-timers#node-timers).
- **An actor's method takes services as parameters** (`Elarion.Actors`, `Elarion.Abstractions`, `Elarion.Generators`, spec 0157, ADR-0323).
  `Report(double temperature, [FromServices] IDurableObjects objects, CancellationToken ct)` is `Report(double temperature, CancellationToken ct)`
  in the facade. Each call gets the services from a DI scope of its own, which ends before the caller has the answer;
  `[FromKeyedServices]` asks by a key. A stream method and the methods of `IActorLifecycle` cannot take one (`ELACT016`). The attribute
  is in the namespace `Elarion.Abstractions.DependencyInjection` and has the name of the one in `Microsoft.AspNetCore.Mvc`, so a file that imports both namespaces writes one of them out. See
  [Services in a method](https://elarion.wimmesberger.dev/docs/concepts/actors/runtime#services-in-a-method).
- **Mail** (new package `Elarion.Mail`, spec 0158, ADR-0311). `IMailer.EnqueueAsync(new OutgoingMail { … })` stores a mail in the caller's
  transaction, and the package sends it once: over Resend, over a relay that takes Resend's request shape, or through an `IMailTransport`
  of the host's own. It tries again while the service is away, lets all mails of an account wait when its key is refused, and follows
  each mail until it is known what became of it. A mail that did not arrive publishes `MailUndelivered`; one that may have been sent is
  `Uncertain` and is never sent again. With `Elarion:Mail:Receipts` set to `Webhook` and `Elarion.WebhookReceivers.AspNetCore`, Resend tells
  what became of a mail at `POST /webhooks/resend`, and a mail that its recipient marked as spam publishes `MailComplained`.
  `Confidential` stores a link or a code encrypted and deletes it once the mail was sent.
  `MailSendOptions.OnceKey` makes a command repeatable. A host composed with `AddElarion` on PostgreSQL or SQLite has it by referencing the
  package and setting `Elarion:Mail:Service`, `ApiKey` and `From`; without a service it captures its mails in Development and does not
  start anywhere else. The [opt-in module](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules) `Mail` has the operations
  `mail.list`, `mail.get`, `mail.sendAgain`, `mail.settle` and `mail.cancel`: name it with `[assembly: OptInModules("Mail")]` and grant
  `ElarionPermissionSets.Mail.Read` or `.Operate`. `ElarionTestFixture.Mail` lists the mails of a
  test host. The migration creates `elarion_mails` and `elarion_mail_attachments`. See [Mail](https://elarion.wimmesberger.dev/docs/capabilities/mail).
- **The mails of ASP.NET Core Identity go through `IMailer`** (`Elarion.AspNetCore`, spec 0158). In a host with `Elarion.Mail`,
  `AddElarionIdentity` sends the links that confirm an address and reset a password as confidential mails, also those of `MapIdentityApi`. An
  `IEmailSender` of the application stays. A host that sets up Identity itself calls `AddElarionIdentityMails()`. See
  [The mails of Identity](https://elarion.wimmesberger.dev/docs/capabilities/identity#the-mails-of-identity).
- **Outgoing webhooks** (new package `Elarion.Webhooks`, spec 0159, ADR-0312). `[WebhookEvent("invoice.paid")]` on a record that implements
  `IWebhookEvent` declares an event for the servers of other companies, and `IWebhookPublisher.PublishAsync` sends it from the caller's
  transaction to every endpoint that chose it: signed after Standard Webhooks, ten attempts within about three days, one request at a time for
  each endpoint. A server that is away rests, one that is gone is switched off and publishes `WebhookEndpointDisabled`. The package calls public
  addresses only, unless `Elarion:Webhooks:AllowedNetworks` names a network. The module `Webhooks` has the operations
  `webhooks.eventTypes.list`, `webhooks.endpoints.*` and `webhooks.deliveries.*`, which nobody may call before the host grants
  `ElarionPermissionSets.Webhooks.Read` or `.Operate`; an endpoint gets only events whose own requirements the caller meets.
  `ElarionTestFixture.Webhooks` lists the published events of a test host. A host composed with `AddElarion` on PostgreSQL has it by referencing
  the package and `Elarion.DataProtection`; SQLite is refused at the start. The migration creates `elarion_webhook_endpoints`,
  `elarion_webhook_events` and `elarion_webhook_deliveries`. See [Sending webhooks](https://elarion.wimmesberger.dev/docs/capabilities/webhooks).
- **Incoming webhooks** (new package `Elarion.WebhookReceivers.AspNetCore`, spec 0160, ADR-0313). `[WebhookReceiver("payments")]` on a record
  that derives from `ReceivedWebhook` takes the webhooks of one sender at `POST /webhooks/payments`, and the `IHandler<T>` of the record works on
  them from the queue `webhooks.payments`. The package checks the signature over the raw body, stores each webhook once and answers before the
  handler runs. It knows Standard Webhooks; an `IWebhookScheme` checks another format, and an `IWebhookSources` knows several accounts or tenants.
  A host composed with `AddElarion` on PostgreSQL has it by referencing the package and setting `Elarion:WebhookReceivers:{name}:Secrets`; it does
  not start without a secret, without a handler or on SQLite. `SendWebhookAsync<T>` of `Elarion.Testing.AspNetCore` sends a signed one in a test.
  See [Receiving webhooks](https://elarion.wimmesberger.dev/docs/capabilities/receiving-webhooks).
- **Hold one key of a queue** (`Elarion.Queues`, ADR-0314). `IQueueControl.HoldKeyAsync(queue, key, until, reason)` lets the messages of one
  key wait until a time, because the system that key stands for is away, while all others go on. The messages that wait use up no attempt.
  `ResumeKeyAsync` ends the hold, `FindHeldKeysAsync` answers which keys are held, and `QueueInfo.HeldKeys` counts them. The migration adds
  the table `elarion_queue_keys`. See
  [Queues](https://elarion.wimmesberger.dev/docs/capabilities/queues#when-one-customers-system-is-away).
- **Client commands** (new package `Elarion.ClientCommands`, spec 0144, ADR-0293). Tell one client, such as a kiosk or an edge agent, to
  do something once, also when it is away now. `[ClientCommand("kiosk.update", Expires = "12h")]` on a record declares it, and
  `IClientCommands.SendAsync(principalId, command)` stores it in the caller's transaction. The client gets its commands one at a time in the
  order of the commits: over its connection with `IClientCommandInbox.WatchAsync`, on whichever node it is connected, or when it calls an
  operation that uses `TakeAsync`. It reports with `ReportAsync`, `ClientCommandEnded` is published once, and the outcome can be read for 90
  days. A command nobody did in time expires. A host composed with `AddElarion` on PostgreSQL has it by referencing the package;
  `AddElarionInMemoryClientCommands()` is for tests. The build reports `ELCMD001`, and a host that declares one and cannot keep it does not
  start. See [Client commands](https://elarion.wimmesberger.dev/docs/capabilities/connections/client-commands).
- **A pooler for tenant stores on PostgreSQL** (`Elarion.Sql.PostgreSql`, `Elarion.Sql`, ADR-0320, spec 0033).
  `PostgreSqlTenantStoreOptions.PoolerConnectionString`, such as `Host=pgbouncer;Port=6432`, names a pooler in transaction mode
  for the connections that serve a tenant. The catalog, migrations, the database commands and creating, exporting and erasing a
  store connect to the server that the catalog's connection string names, so one process serves through the pooler, migrates at
  start and provisions tenants. Nothing is prepared through the pooler unless its string gives `Max Auto Prepare`. The
  documentation used to put the pooler in front of the whole server: if you did, nodes can miss client events, settings changes
  and the hints that wake the workers, without an error, and a migration can leave its lock behind on a connection of the
  pooler. Point the catalog's connection string at the server and name the pooler here. A host that also uses `RunAs` refuses to start. **Breaking** for your own `ITenantStoreProvider`: add `CreateDirectDataSource`, which
  returns what `CreateDataSource` does when no pooler is involved. See [A pooler in front of the tenants'
  databases](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores#a-pooler-in-front-of-the-tenants-databases).
- **Resource filters on the SQL tier** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, `Elarion.Generators`, ADR-0287,
  spec 0138). `[ResourceFilter<Contact>]`, until now for EF Core entities, declares which rows of a `[SqlRecord]` a caller may
  access: owner, tenant claim, shares, a bypass permission or role, and further grants (`Allow`) and scopes (`Require`) as
  static methods that answer a `SqlStatement`. A list splices `ContactAccess.Allows(user, operation)`, and
  `[RequireResource(typeof(Contact))]` runs the same predicate for one key, registered with the module. `Denies` answers the
  hidden rows. An anonymous caller and one without the tenant claim get nothing. The build reports `ELSQL080`, and
  `ELMOD007` for two registered filters of one record. `ResourceGrantSql.SharedWith` is the share lookup for a statement of
  your own. A keyed `IResourceAuthorizer` written by hand for such a record can go. A filter over a type that is a `[SqlRecord]`
  is no `IQueryAuthorizer<T>` any more; for an EF Core query, map a type without `[SqlRecord]`. See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#on-elarionsql).
- **Who may see a record, on the SQL session** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, spec 0143, ADR-0292). A
  `[ResourceFilter<Contact>]` over a `[SqlRecord]` also has `ContactAccess.AllowsPrincipal(principals, "u.id", operation)`, a
  predicate over a row and a candidate: a statement that splices it lists the principals who may access the row, by the owner,
  the shares and the bypass, with the roles and claims of an `ISqlPrincipalDirectory<TKey>`. `DeniesPrincipal` is its
  complement. A filter with `TenantProperty`, `Allow` or `Require` has neither. An alias of an authorized table must not start with
  `elarion_`. See [Who may see a record](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#who-may-see-a-record).
- **Further rules in a `[ResourceFilter]` on EF Core** (`Elarion.Abstractions`, `Elarion.EntityFrameworkCore`, ADR-0287). `Allow`
  (grants) and `Require` (scopes, which a bypass does not lift) name static members of the filter class typed
  `IQueryAuthorizer<T>`, made with `QueryAuthorizers`. The list, the point check and "who may see this record" follow them, so a
  composed rule no longer needs a second class and a registration. A name that is no such member is `ELRES006`. `IdProperty` is
  now nullable; unset, it is still `Id` for an entity. See
  [Rules the properties do not express](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#rules-the-properties-do-not-express).
- **ASP.NET Core Identity without EF Core** (`Elarion.Identity`, new; `Elarion.Sql`, `Elarion.AspNetCore`, ADR-0288, spec
  0139). `AddElarionIdentity<TUser, TRole>().AddElarionPostgreSqlStores<TUser, TRole, TKey>()` keeps users, roles, claims, external
  logins, tokens, second factors, lockout and passkeys on the SQL session, so they commit with the handler's other writes. The user and
  role are the application's own `[SqlRecord]` types, and a property more is a column more. The migration stream `Elarion.Identity`
  creates the tables, takes over those of Elarion's EF Core model as they are, and renames a stock `IdentityDbContext`'s
  `AspNet*` tables in place with `AspNetTables = AspNetIdentityTables.Rename`; no row is copied. The people directory over them is
  `AddElarionPostgreSqlIdentityPeopleDirectory`, and `ISqlPrincipalDirectory<TKey>` is the principal directory of the SQL tier. The stores
  work with Native AOT; ASP.NET Core's `AddIdentity` does not, so a native host registers its parts, as the page shows.
  `ElarionIdentityOptions` is now in the assembly `Elarion.AspNetCore`. A hand-written `ISqlRecord<TSelf>` has three more members to
  implement. See [Identity on the SQL session](https://elarion.wimmesberger.dev/docs/capabilities/identity#on-the-sql-session).
- **Open connections and streams end with their sign-in** (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`, `Elarion.Connections`,
  `Elarion.ClientEvents.AspNetCore`, `Elarion.AspNetCore`, `Elarion.Grpc`, `Elarion.AppPasswords`, `Elarion.Devices`, spec 0141, ADR-0290).
  When an app password or API token is revoked, expires or is replaced, a service account is disabled, deleted or loses a role, or a
  device is blocked, what it has open ends on every node: connections, the client events stream, stream handlers, journals, ordered
  streams and gRPC streams. Within a second on nodes that share the PostgreSQL database, else within a minute; a stream that is
  opened again is answered `401`. Nothing has to be registered for these. An application with accounts of its own implements
  `ISignInCheck`, registers it with `AddElarionSignInCheck<T>()` and calls `ISignIns.ChangedAsync(userId)` where it closes an account.
  An answer it keeps open itself enters the same list with `IOpenSignIns`. A check that fails ends nothing. The meter is `Elarion.SignIns`. See
  [Open connections end with the sign-in](https://elarion.wimmesberger.dev/docs/capabilities/open-sign-ins).
- **A person who was locked out loses what is open, with ASP.NET Core Identity** (`Elarion.AspNetCore`, spec 0141, ADR-0290). With
  `AddElarionIdentity`, connections and streams end within a minute, without code of the application, when the person is deleted, locked
  out, refused by `SignInManager.CanSignInAsync`, loses a role or gets a new security stamp, for example with a changed password; app
  passwords outlive the stamp. After a password change call `SignInManager.RefreshSignInAsync`, or the person's own page gets no stream
  either. `AddElarionIdentitySignInCheck<TUser, TRole>(canSignIn)` adds a rule of the application, and the check on a host that sets
  up Identity itself. See
  [ASP.NET Core Identity](https://elarion.wimmesberger.dev/docs/capabilities/open-sign-ins#aspnet-core-identity).
- **Many rows are upserted in one write on the SQL session** (`Elarion.Sql`, spec 0140, ADR-0289). A `[SqlRecord]` that has
  `UpsertAsync` gets `UpsertManyAsync(rows)`: it inserts the rows whose key is new and updates the stored ones, all or none,
  in one statement on PostgreSQL and row by row in one transaction on SQLite. The rows are a list or an
  `IAsyncEnumerable<T>`, which is written as it arrives. A key given twice throws `ArgumentException`
  and stores nothing. `UpsertManyAsync(rows, $"ON CONFLICT (…) DO UPDATE SET …")` takes your own conflict clause, to match on
  other columns, update chosen ones, compute a value or add a condition (PostgreSQL). `InsertManyAsync` with a suffix behaves
  as before: a `DO UPDATE` suffix still runs one insert per row, so replace it for many rows. See
  [Upsert many rows](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#upsert-many-rows).
- **A rate limit on an operation** (new package `Elarion.RateLimiting`, spec 0137, ADR-0286). `[RateLimit("pairing")]` on an
  operation names a policy, and `AddElarionRateLimit("pairing", permits: 10, window: TimeSpan.FromMinutes(1))` says in the host what
  it allows. The operation wire, routes, connections, MCP, agents and gRPC share one count per user, device or network address, and
  refuse a call over it before the handler runs, most of them before they read the request. A policy also takes a key of the host
  and any `RateLimiter`, so that one that counts for all nodes can be used. The host does not start without a policy an operation
  names. `ClientConnection.RemoteAddress` and `CallerAddress` say where a caller is; a transport of your own can ask early with
  `OperationRoute.AdmitAsync`.
- **An error kind for a caller that called too often** (ADR-0286): `ErrorKind.RateLimited`, `AppError.RateLimited(message, retryAfter)`
  and the code `rate_limited` with `RateLimitedData`. It answers `429` with `Retry-After` over HTTP, `ResourceExhausted` over gRPC and
  `-32007` in JSON-RPC; the generated client has `isRateLimited`; a job, a queue message or a journal
  entry whose handler answers it is tried again. A `switch` over
  `ErrorKind`, or over the generated client's `RpcErrorKind`, has one more case.
- **The key ring in the database** (`Elarion.DataProtection`, spec 0100, ADR-0261). Reference the package and
  set `Elarion:KeyRing:MasterKey`, and the Data Protection key ring lives in the application's PostgreSQL, every entry
  encrypted under that one master key. A dump, the master key and the server's roles then restore secret settings, protected
  columns, the Web Push key pair and sign-ins, in any directory. `dotnet run -- key-ring new-master-key` makes the master
  key. Outside Development a host with a missing, damaged or wrong one refuses to start and changes nothing, instead of
  making a new key ring. The master key changes node by node while the application runs (`PreviousMasterKey`, then
  `key-ring retire-master-key`); `key-ring check` says whether it opens a database, and `key-ring revoke-keys` answers a
  leak. **A key ring you configured with `PersistKeysTo…` is taken over**: keep that call for one release, and
  `SetApplicationName` for good. A host without `AddElarion` calls `AddElarionPostgreSqlKeyRing(configuration)`. See
  [Key Ring](https://elarion.wimmesberger.dev/docs/capabilities/key-ring).
- **One transaction per item on the SQL session** (`Elarion.Sql`, spec 0015, ADR-0142).
  `unitOfWork.RunEachInTransactionAsync(ids, work, logger, ct)` on the injected `IUnitOfWork` runs the work once per item,
  each in its own transaction: `true` commits, `false` skips, an exception rolls back
  that item only and is logged with it, a cancellation ends the run, and the result has the counts. Use it in place of a
  hand-written loop over `BeginAsync` and `CommitAsync` in a `[NoTransaction]` job. See
  [One transaction per item](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#one-transaction-per-item).
- **Queues** (`Elarion.Queues`, new; `Elarion.Abstractions`, `Elarion.Generators`, `Elarion.Testing`, ADR-0275, spec
  0126). `[Queue("media.make-thumbnail")]` on a record makes it a message: `IQueue<T>.EnqueueAsync` sends it in the
  caller's transaction, and its one handler, an `IHandler<T>` or an `IHandler<Batch<T>>`, takes it in a transaction that
  also ends it. A failed batch is tried again in halves until the failing message stands alone. `Key` keeps two messages
  of one key from running at once, `InOrder` runs them in the order of their commits, `OneWaiting` keeps one waiting per
  key. A handler of `DeadMessage<T>` learns of each message that failed for good. Limits per node and across nodes,
  priorities, weights and `IQueueControl` (pause, resume, list) work per queue; settings are in `Elarion:Queues`. A
  message that is done is deleted. On PostgreSQL and SQLite, with and without EF Core, with a store per tenant and with
  Native AOT. `host.Queues` lists and runs messages in tests. A package builds a layer of its own on `IQueueStore` and
  `QueueHandlerDescriptor`, with its own retry delay, lists, merges and a record it writes in the transaction of each end;
  jobs, workflows and durable objects are such layers. The build reports `ELQUE001` to `ELQUE006`. See
  [Queues](https://elarion.wimmesberger.dev/docs/capabilities/queues).
- **Queue messages that expire, and consumers outside the application** (`Elarion.Queues`, `Elarion.Abstractions`,
  `Elarion.Generators`, spec 0142, ADR-0291). `[Queue(…, Expires = "15m")]` or `EnqueueOptions.ExpiresAt` says until when a message may
  begin; one that did not is taken out, never holds its key back, and reaches a handler of `DeadMessage<T>` with the error
  `queue.expired`. `[ConsumedOutside]` replaces the handler of a message by a program outside the application: the application's
  operations take messages for it with `IOutsideConsumer<T>`, for a time, and complete, fail or extend them in their own
  transaction. A package does the same by name and key with `IQueueStore.TakeAsync` and its companions. The tables of the queue get a second
  migration, with three columns and three indexes. An implementation of `IQueueStore` of your own needs the five new methods; a `switch` over
  `MessageOutcome` has the new case `Expired`; `QueueHandlerDescriptor.OpenAsync` and `DispatchAsync` are no longer `required` and may be
  `null` for a consumer outside. A second `AddElarionQueues` now adds its options to those of the first, `RunWorker` included. See
  [A consumer outside the application](https://elarion.wimmesberger.dev/docs/capabilities/queues#a-consumer-outside-the-application).
- **Journals** (`Elarion.Journals`, new; `Elarion.Abstractions`, `Elarion.Generators`, `Elarion.Testing`, ADR-0275, spec
  0113). `[Journal("orders", Key = nameof(OrderId))]` on an abstract record and `[JournalEntry("paid")]` on the types that
  derive from it make a journal: `IJournal<T>.AppendAsync` writes an entry in the caller's transaction, and every handler
  with `[ConsumeJournal("name")]`, of an entry or of a `Batch<T>`, reads them from a position of its own that moves in its
  transaction. Each consumer gets the entries of a key in the order of their commits, and none that committed late is
  skipped. What fails goes to the consumer's private queue with the later entries of its key; the others go on. A
  consumer may start at the beginning, be paused, and read again (`IJournalControl`). Entries are kept for `KeepDays` and
  dropped by partition on PostgreSQL. Settings are in `Elarion:Journals`; `host.Journals` lists entries and runs consumers
  in tests; the build reports `ELJRN001` to `ELJRN005`. On PostgreSQL and SQLite, with and without EF Core, with a store
  per tenant and with Native AOT. See [Journals](https://elarion.wimmesberger.dev/docs/capabilities/journals).
- **Streams from a journal** (`Elarion.Abstractions`, `Elarion.Journals`, `Elarion.AspNetCore`, spec 0124, ADR-0052).
  `IJournalReader<T>.ReadAsync` answers the entries of a journal, or of one key of it, after a position and goes on with what is
  appended. A stream handler returns them as `JournalItem<T>`, and `ElarionHttpResults.ToJournalStreamResult` serves them as
  Server-Sent Events whose ids are the entries' numbers. So a browser goes on where it was on whatever node, also after a
  restart, without an actor or a route to its node. A position whose entries are gone is a 409, `journal.position_lost`.
  A journal without consumers now numbers its entries and lets the old ones go too. See
  [Reading it as a stream](https://elarion.wimmesberger.dev/docs/capabilities/journals#reading-it-as-a-stream).
- **A notification is sent per device, with a retry** (`Elarion.WebPush`, spec 0123).
  `IWebPushQueue.EnqueueToUsersAsync` writes one message for each device of the recipients in the caller's transaction. A
  device whose push service fails is tried again alone, at the time the service names, until the notification's time to live
  has passed; a refusal that no retry heals is a dead message with the reason. `IWebPushSender` still sends at once, and
  has `SendToSubscriptionAsync` for one device. `Elarion.WebPush` now brings `Elarion.Queues`. An implementation of
  `IWebPushSender` of your own needs the new method. See
  [Web Push](https://elarion.wimmesberger.dev/docs/capabilities/web-push#sending).
- **Operators see the dead messages of every queue** (`Elarion.Jobs`, `Elarion.Abstractions`, `Elarion.Queues`, spec 0122).
  `jobs.deadMessages.list`, `get`, `retry`, `remove` and `retryMany` work on what failed for good in the application's queues
  and at its event and journal consumers; a failed job stays in `jobs.list`. The operator page has a section for them. The
  permission set `Read` holds the first two and `Operate` all five, so a role with either set may call them after the
  update; a host that checks its grants in with `ElarionGrantSnapshot` sees the difference. For code there are
  `IQueueControl.FindDeadAsync`, `IQueueStore.CancelDeadAsync`, and in `MessageFilter` a cursor (`After`) and
  `ExceptNamePrefix`. See
  [Operating jobs](https://elarion.wimmesberger.dev/docs/capabilities/operating-jobs#dead-messages).
- **A package builds on jobs without their tables** (`Elarion.Abstractions`, `Elarion.Jobs`, ADR-0275).
  `IJobStore.EnqueueAsync(command, id, parent, ct)` enqueues a job under an id and for a parent of the caller's, a
  `JobParent(resource, id)`. The `IJobParentObserver` of the resource is told of its end once, in the transaction that ends
  it (`EndedAsync`), and says whether the parent has recorded that end, or has ended itself (`HasRecordedAsync`): `IJobs.RetryAsync` then answers
  `JobRetryOutcome.RecordedByParent` and changes nothing. `IJobStore.DeleteEndedAsync` deletes ended jobs. Workflows run
  their steps through it.
- **A job keeps the trace it was enqueued in** (`Elarion.Abstractions`, `Elarion.Jobs`, spec 0165). `JobInfo.TraceId` is the
  reference an error message shows, and `jobs.list`, `retryMany` and `cancelMany` filter by `traceId` in a time of at most 31
  days. The Jobs page has the filter, finds a pasted trace id in the application's search, and shows the way to the jobs of a
  trace on every page that shows a record with one. A step's job shows its run. The migration stream `Elarion.Jobs` has a
  version 2.
- **Jobs of a key in order** (`Elarion.Jobs`, `Elarion.Abstractions`, `Elarion.Generators`, spec 0104, ADR-0260).
  `[JobKey("order", nameof(Command.OrderId), InOrder = true)]` runs the jobs of one key one after another, in the order in
  which their enqueues committed; jobs of other keys run beside them. A job keeps its place through its retries. One that
  failed or was interrupted for good blocks the jobs behind it until it is retried or skipped
  (`IJobs.CancelAsync`), unless the key declares `ContinueAfterFailure = true`. `JobInfo.Blocked` marks a job that waits
  behind another one and `JobInfo.HoldsKey` the ended one that stands in the way; the operator page shows both.
  `jobs.cancel` and `jobs.cancelMany` skip such a job. Two enqueues for one key wait for each other's commit, so keep the
  enqueuing transaction short. `ELJOB006` also reports `InOrder` beside another `WhenWaiting` than `Add`, and
  `ContinueAfterFailure` without `InOrder`.
  Keys without `InOrder` behave as before.
- **A job bound to a role** (`Elarion.Jobs`, `Elarion.Abstractions`, spec 0104, ADR-0232). `JobOptions.Role` names the
  role whose holder alone runs the job (`IRoleLease`). While nobody holds the role, the job waits without using up an
  attempt and without holding up another job; `JobInfo.Role` tells it.
- **Insert the rows of a query by column name** (`Elarion.Sql`, spec 0091, ADR-0250).
  `db.InsertFromAsync<StockLevel>($"SELECT … ")` inserts what a query answers in one statement: the record supplies the column
  list, and the query's columns are matched by name. `InsertMissingFromAsync` leaves a row with a stored
  key as it is, `UpsertFromAsync` updates it, and `InsertFromReturningAsync` answers the rows as stored. `db snapshot` describes
  the whole insert, and `ELMOD032` reports one into a record another module writes. Rebuild every project that declares a
  `[SqlRecord]`.
- **Copy a stream of rows** (`Elarion.Sql`, spec 0091, ADR-0250). `CopyInAsync` takes an `IAsyncEnumerable<T>` and holds none of
  its rows; the connection is asked for once the first row is there.
- **Read a query in batches** (`Elarion.Sql`, spec 0091, ADR-0251). `db.QueryBatchesAsync<T>($"…")` yields lists of 10,000 rows
  through a cursor in the caller's transaction, and the session can write between two of them. PostgreSQL only.
- **A permission with alternatives** (`Elarion.Abstractions`, `Elarion.Generators`, `Elarion.ClientEvents`,
  `elarion-client-generator`, `@swimmesberger/elarion-contributions`, spec 0134, ADR-0283):
  `[RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.SupplierInvoices.Read])]` admits a caller who holds
  any one of the permissions, on operations, streams and client events. The schema exports it as `requires.anyOfPermissions`,
  and `canCall` decides it. Use it where a handler checked the second permission by hand. Generate the client again.
- **Ask one connected client and wait for its answer** (`Elarion.Connections`, spec 0133, ADR-0282). `[ClientCall("mower.scan")]`
  on a record that implements `IClientCall<TResult>` declares a client call, and `IClientCalls.CallAsync` asks a connection, or one
  connection of a principal, with it. The call is sent at most once and never kept, ends within its time, and fails with a code
  that says whether the client can have done something. Every codec that implements `InvokeAsync` carries it; a
  `ClientCallException` lets one say "not ready", "busy", "unknown" or "failed". `IUnitOfWork.IsOpen` says whether a transaction is
  open; a client call refuses to run inside one.
- **Client calls across nodes** (`Elarion.Connections`, ADR-0282). On a host that names PostgreSQL, `IClientCalls` reaches a
  client on whichever node it is connected to. The call is a short-lived row in the unlogged table
  `elarion_client_calls`, and there is no directory of connections. A host without `AddElarion` calls
  `AddElarionPostgreSqlClientCalls()`. Devices use it, so a host with devices has the migration stream `Elarion.Connections`
  too: one more table with the next migration.
- **Ask a device and wait for its answer** (`Elarion.Devices`, `Elarion.Devices.AspNetCore`, `Elarion.Devices.Client`, spec 0133).
  `IDeviceCalls.CallAsync(deviceId, call)` makes a client call to a device the caller sees, for a question that somebody waits
  for; a command stays the way to have something done later as well. The device protocol carries it as a JSON-RPC request of the
  server with an `id`, one at a time per device, and `DeviceClientOptions.OnCall` answers it. The subprotocol stays
  `elarion.device.v1`. Firmware that knows no calls works as before; give it the one new rule, to answer a request it does not
  know with the error `-32601`, and the caller learns that at once instead of waiting. `AddElarionInMemoryDevices()` now adds
  the connection kernel too.
- **A cache header on `ElarionFile`** (`Elarion.Abstractions`, `Elarion.AspNetCore`, spec 0135, ADR-0285): `CacheControl`, as on
  `ElarionStreamedFile`, so a handler says `private, no-store` for a file that is one person's own and the host sets no header
  for it. `ElarionFile` is a record now: `await pdf.ToElarionFileAsync(name, ct) with { CacheControl = "private, no-store" }`.
  The JSON envelope has a `cacheControl` when it is set, so a cached or replayed file keeps it.
- **A copy button, a segmented control and a field without a form** (`@swimmesberger/elarion-ui`,
  `@swimmesberger/elarion-ui-headless`, spec 0112). `CopyButton` copies a text, shows whether it worked and tells a screen
  reader, also on a page under plain `http` and in a dialog there; `copyText` does it for a control of your own.
  `SegmentedControl` picks one of a few visible choices, typed by their values, as radio buttons. `Field` gives a control
  the label, description, error and ARIA wiring of `FormField` without a `CommandForm`. `ErrorState` offers its support
  reference for copying.
- **A confirmation runs its action** (`@swimmesberger/elarion-ui`, spec 0112). `useConfirmDialog`'s
  `confirm(request, action)`, and `ConfirmDialog` with an `onConfirm` that returns a promise, stay open and blocked while the
  action runs, close when it succeeds and show the error when it fails. The request also takes a description of any nodes,
  `content` between the description and the buttons, and `requiredText`, which the person has to type; `confirmDisabled` holds
  the button back. The focus returns to where it was when the dialog closes.
- **`PageHeader` has places for `back`, `icon`, `status` and `meta`** (`@swimmesberger/elarion-ui`, spec 0112). Its actions wrap
  on a phone, and a long title breaks instead of widening the page.
- **Success and warning have a tone** (`@swimmesberger/elarion-ui`, spec 0114, ADR-0271). `theme.css` defines `--success` and
  `--warning` for light and dark, and `Badge` has a variant for each. An application with tokens of these names keeps its
  values.
- **Alerts, relative times, facts and progress** (`@swimmesberger/elarion-ui`, `@swimmesberger/elarion-ui-headless`, spec
  0114). `Alert` is a message in the page, with an icon per variant, an action and a close button. `RelativeTime`, and the
  column `c.relativeTime(…)`, say "5 minutes ago" with the exact time beside it and stay right while the page is open;
  `labels.formatRelativeTime` and `useNow` do it for a text of your own. `Facts` and `Fact` list labelled values, and
  `Progress` is a bar that needs a name.
- **`ErrorState` has a compact form and a `message`** (`@swimmesberger/elarion-ui`, spec 0114): a line or two beside other
  content, for the failure of an action outside a form, and a text of the page's own instead of the one for the error's
  kind. `classifyError` answers a classified error with itself.
- **A closed action says why** (`@swimmesberger/elarion-ui`, `@swimmesberger/elarion-ui-headless`, spec 0115). `GatedButton`
  stays in its place when the caller may not call its method and names the missing permission, also by touch and keyboard.
  `DataTable` still hides such row actions; `refusedActions="explain"` shows them closed, and an action's `refusal` closes it
  on the rows that refuse it. Label a permission with `permission.<name>`. `refusalText` gives the text to other controls.
- **Bulk actions on a table's selection** (`@swimmesberger/elarion-ui`, spec 0115). `bulkActions` on `DataTable` make the rows
  selectable and show a bar with the count and the actions. It waits for a promise and clears the selection when it succeeded.
- **Notifications, query states and secrets** (`@swimmesberger/elarion-ui`, spec 0115). `useToaster` gives the shell its
  `notify` and shows the notifications, so an application needs no toast library for them. `QueryState` shows a query that
  loads, failed or has data, and keeps the data when a later query fails. `SecretInput` and `SecretField` hide a value until
  the person asks to see it, and copy it without showing it.
- **A device is a row Elarion knows** (`Elarion.Devices`, spec 0111, ADR-0269). `IDevices`
  creates, lists, renames, blocks, unblocks and retires devices, each with an id, a kind and a name, in the caller's unit
  of work. A code pairs a device in one transaction with the application's own rows, and a device that made its own token
  repeats the request when the answer was lost. A **device token** is stored as its SHA-256; `ReplaceTokenAsync` renews one
  while the current one keeps working, and `ImportAsync` takes over devices whose application issued tokens itself. A chip
  that is already a device is refused, and the operator reads which one it is, or issues a code with `AdoptKnownHardware`
  that pairs it as that device. Handlers read the calling device with `ICurrentUser.GetDeviceId()` and `GetDeviceKind()`,
  and permissions can be granted to its roles, `device` and `device:{kind}`.
- **What a device last said, and whether it is still there** (`Elarion.Devices`, spec 0120,
  ADR-0270). `[DeviceKind("greenhouse.valve", OfflineAfter = "3m")]` on a class that implements `IDeviceKind<TStatus>` declares
  a kind of device, the type of its status and how long it may be silent. `IDevices.ReportAsync` takes the versions a device runs, its
  uptime, its status and what happened to it; `GetStatusAsync<TStatus>` and `ListHistoryAsync` read them back. `Device` has
  `LastSeenAt` and `Presence`, and a device that is silent for too long is marked offline once, with the integration events
  `DeviceWentOffline` and `DeviceCameBack`. An outage of the server marks nobody. The list also narrows by presence,
  software version and a text. During a rolling deployment a node of the earlier version notes no contacts, so a device that
  moves to one can be marked offline until that node is gone.
- **A page needs no `JsonSerializerContext`** (`Elarion.Generators`, spec 0119, ADR-0149): the generated JSON metadata of a
  module now covers closed generic classes and records, `OffsetPage<T>`, `Page<T>` and your own such as `Batch<Item>`,
  read and written under Native AOT too. Delete the context a module held for its pages alone; one that stays keeps working.
  `ELRPC016` still names a page whose item the generator does not describe, with the item's reason.
- **The client hook of a module's UI package is generated** (`elarion-client-generator`, spec 0119): `--framework elarion-ui`
  with a module's schema writes `module-client.ts`, whose `use{Module}Client()` binds the module's client to the shell's
  transport for `@swimmesberger/elarion-ui-headless`, with the limits, sort keys, presets and decisions the schema has. Add the
  option to the package's `gen:rpc` script, import the hook from `./generated/module-client.js` and delete `src/client.ts`. The
  `elarion-ui-package` template does so from the start.
- **A host answers for its health, its database included** (`Elarion.AspNetCore`, spec 0116, ADR-0272).
  `app.MapElarionHealth()` maps `GET /healthz`: `200` when the database answers within two seconds and every health check
  registered with ASP.NET Core's `AddHealthChecks()` passes, else `503`. Everyone may ask, and the reason is in the log only.
  The command `health` asks the running server and ends with 0 or 1, for a container image without a shell; it finds the
  address in the server's settings, and `--address` names another. `IDatabaseProbe` (`Elarion.Abstractions`) is the question
  behind it, answered by `Elarion.Sql`.
- **A host waits for a PostgreSQL that comes up later** (`Elarion`, spec 0116, ADR-0272): see *Changed*.
- **Tests run the published host** (`Elarion.Testing`, `Elarion.Testing.PostgreSql`, spec 0118). `ElarionHostProcess` starts
  the executable on a port of its own, waits for its health or a line of its log, runs its commands and ends it.
  `CallOperationAsync` calls an operation over any `HttpClient`, `TestIdentityProxy` signs people in as a reverse proxy does,
  and `PostgreSqlTestRelay` cuts, freezes and restores an application's connection to its database.
- **Operators work with devices without handlers of yours** (`Elarion.Devices`, spec 0120): the package has the module
  `Devices` with the operations `devices.list`, `.get`, `.history`, `.create`, `.rename`, `.assignKind`, `.issueCode`,
  `.revokeCodes`, `.block`, `.unblock` and `.retire`, the permission sets `devices:read` and `devices:operate`, and the client
  event `devices.changed`. No role holds the permissions until the host grants them, and no device can call the operations,
  whatever it is granted. A host that references the package has the module now, and does not start without a device store:
  register one, or name `Devices` in `[assembly: SwitchableModules(…)]` and set `Modules:Devices:Enabled` to `false`.
  The enums `DeviceState`, `DevicePresence`, `DeviceHistorySource` and `DeviceCredentialKind` are written to JSON by name.
- **A device is told its configuration and its commands** (`Elarion.Devices`, spec 0121, ADR-0280). A kind that implements
  `IConfiguredBy<TSource>` has a configuration, whose content the application answers and Elarion does not store;
  `IDeviceConfigurations.ChangedAsync` raises the version wanted in the caller's unit of work, and the state says what the device
  applied or why it could not. `[ClientCommand("water")]` on a record that implements
  `IDeviceCommand<TKind, TResult>` declares a command with typed arguments and result.
  `IDeviceCommands.SendAsync` stores one in the caller's unit of work, a device gets them one at a time and in order, each expires,
  and `DeviceCommandEnded` is published once. A device that polls asks with `IDevices.TakeOpenWorkAsync`; one that is connected is
  told through `IDeviceLinks` on whichever node, and has one link in the whole application. New operations `devices.commands.list`
  and `devices.commands.cancel`, both in the permission set `devices:operate` and the first in `devices:read`; `devices.get` shows
  the state of the configuration. A command follows the rules of a client command and is kept by `Elarion.ClientCommands` (spec 0144,
  ADR-0293), which `Elarion.Devices` brings along; on PostgreSQL it is a message of the queue `devices.command` beside its record
  (spec 0142, ADR-0291), so `IQueueControl` can pause them, at least one node has to run the queue's worker, and one unit of work
  sends to 5,000 devices. `State` and
  `Presence` of the client event `devices.changed` are absent when only the configuration or a command changed. The tables
  come with the migration streams `Elarion.Devices.Work` and `Elarion.ClientCommands` and version 5 of `Elarion.Devices`.
- **Devices connect without a protocol of yours** (`Elarion.Devices.AspNetCore`, spec 0121, ADR-0280).
  `app.MapElarionDeviceProtocol("/device")` serves the published device protocol, JSON-RPC 2.0 over a WebSocket with the
  subprotocol `elarion.device.v1` and by `POST` for devices that sleep: pairing, reports, configurations, commands, token
  renewal and the application's operations that are available over connections. It signs devices in by their token itself,
  needs `UseWebSockets()`, and has no rate limit until the host adds one. The page
  [Device protocol](docs/reference/device-protocol.mdx) is for whoever writes firmware, with test vectors in
  `tests/device-protocol/vectors.json`.
- **Updates of device software** (new package `Elarion.Devices.Updates`, spec 0131, ADR-0281). A build signs a release, an
  image of up to 8 MB with a manifest, and adds it with `deviceUpdates.releases.add`; an operator rolls it out to a few
  devices first and then a number at once, in a window of the day if wanted, and the rollout stops by itself after failures.
  The device protocol offers the release with the answers to hellos and reports and serves the image in ranges. The device
  checks the signature with a key of its own, so the server cannot install software. `DeviceClient.OnUpdate` does the
  device's part in .NET, and `tests/device-protocol/releases.json` has signed releases to test firmware with. The NuGet package
  carries the UI package `@swimmesberger/elarion-device-updates`, the page for operators: mount it with `...deviceUpdates(rootRoute)`.
- **A device in .NET** (new package `Elarion.Devices.Client`, spec 0121). `DeviceClient` pairs, holds a link or polls, reports,
  applies configurations and runs commands by callbacks, returns after a lost link at a random moment, and answers a command that
  comes twice from memory. For devices that run .NET, for simulators and for tests, with no host and no database, also under
  Native AOT.
- **The Devices module has its page** (`Elarion.Devices`, spec 0130). The NuGet package carries the UI package
  `@swimmesberger/elarion-devices`: the devices with their filter, one device with its status, configuration, commands and
  history, and pairing with a code and a QR code. Mount it with `...devices(rootRoute)`. The extension point `deviceKinds`
  gives a kind its label, a panel of yours and the text of its QR code. The new operation `devices.kinds`, in both permission
  sets, lists the declared kinds with the names of their commands. The page needs `uqr` beside the packages of the Jobs page.
- **`JsonRpcDispatcher` serves the operations of the transport it is given** (`Elarion.JsonRpc`): a new last constructor
  parameter, `OperationTransports.Rpc` as before unless a host says otherwise. One behind a socket passes
  `OperationTransports.Connection`.
- **A client event can require a policy** (`Elarion.ClientEvents`, `Elarion.Generators`): `[RequirePolicy("…")]` on an
  `IClientEvent` contract, or `RequirePolicy("…")` on the topic options, is checked when a client subscribes, together with
  the permissions and roles. It had no effect on a contract before.
- **A device signs in on every endpoint** (`Elarion.Devices.AspNetCore`, new, spec 0111, ADR-0269): `AddElarionDevices()` is
  the authentication scheme for `Authorization: Bearer {deviceId}.{token}`, on operations, uploads, downloads and WebSocket
  upgrades. It leaves other bearer credentials to other schemes, and `ForwardWithoutCredentialTo` lets people and devices call the
  same routes. Every refused credential gets the same `401`, and a blocked device with the right token `403`.
  `DeviceRateLimit.PartitionKey(context)` is the key of a rate limit per device, or per network for a caller that is none.
- **Blocking a device ends its open connections** (`Elarion.Devices`, spec 0111): so does retiring it or pairing it
  again. On a host with `AddElarionConnections()` they end as `Revoked` on every node within a second of the commit, and
  within a minute when the notice between the nodes is lost. Connections of people are not touched, whatever their id.
- **The server ends a connection, with a reason and a deadline** (`Elarion.Abstractions`, `Elarion.Connections`,
  `Elarion.Connections.AspNetCore`, `Elarion.Testing`, spec 0110, ADR-0268).
  `IClientConnectionSink.CloseAsync(reason)` closes on every transport, with `Requested`, `Replaced`, `Revoked` or
  `ServerStopping`, which a WebSocket client receives as `1000`, `4001`, `1008` or `1012`. No message is handled after the
  call, one being handled may finish, and a client that does not answer is cut off after `CloseTimeout` (new on
  `ElarionConnectionSocketOptions` and `WebSocketConnectionSettings`, 3 seconds) or TCP's `ShutdownGracePeriod`. The codec
  and the observers learn how a connection ended from a `ClientConnectionEnd`, and the metric `connection.closed` carries
  it as `elarion.connection.end`. A stopping host closes its connections as soon as it begins to stop, instead of waiting
  its whole shutdown timeout for WebSocket clients, and refuses new WebSockets with `503` and `Retry-After`.
- **A client that does not read or is gone has a limited cost** (`Elarion.Connections.AspNetCore`,
  `Elarion.Connections`, spec 0110): a WebSocket endpoint admits `MaxPendingSends` sends per connection, 256 by default,
  and refuses more at once; on both adapters a send that is not taken within `SendTimeout`, 30 seconds by default, ends the
  connection; `KeepAliveTimeout` on a WebSocket endpoint ends a connection whose client answers no ping. All of them, and
  TCP's `ShutdownGracePeriod`, can be set per connection.
- **A refused WebSocket learns why, and subprotocols are negotiated** (`Elarion.Connections.AspNetCore`, spec 0110):
  `WebSocketConnectionAdmission.Refuse(status, retryAfter)` answers the upgrade request with a status from 400 to 599 and
  `Retry-After`, together with the headers the handler set. `ElarionConnectionSocketOptions.Subprotocols` lists what an
  endpoint speaks, in its order of preference; the handshake context and the connection show the selected one as
  `Subprotocol`, and a client that offers none of them gets `400`.
- **One connection per principal** (`Elarion.Connections`, `Elarion.Connections.AspNetCore`,
  spec 0110, ADR-0268): with `SingleConnectionPerPrincipal` on a WebSocket or TCP endpoint, off by default, a device that
  connects again replaces its older connection on that endpoint of the node. The older one ends as `Replaced` and is
  unregistered before the new one is registered, so observers never see a device go offline after it came back.
- **Several statements in one round trip** (`Elarion.Sql`, spec 0103, ADR-0263): `db.CreateBatch()` collects statements
  that do not need each other's answers, and `await batch.RunAsync(ct)` sends them together. `Query`,
  `QueryFirstOrDefault`, `QuerySingleOrDefault`, `QueryValue`, `QueryValueOrDefault`, `QueryValues` and `Execute` take what
  the session's methods with `Async` take; each answers a `SqlBatchResult<T>` whose `Value` is there after the run. A batch
  joins the open transaction, is all or nothing without one, throws the provider's exception unchanged and names the
  statement that failed in `batch.Failed`. Its fixed-text statements are described and checked like the session's, so run
  `db snapshot` after adding one. On SQLite the statements run one after another with the same results, and so they do on a
  PostgreSQL session made without `UsePostgreSql`, until it is given `PostgreSqlBatchDriver.Instance`
  (`Elarion.Sql.PostgreSql`), the new `ISqlBatchDriver`. `ELSQL079` warns
  about a batch that is created and never run.
- **Declared queries in a statement batch** (`Elarion.Sql`, spec 0103, ADR-0263): `batch.Add(CountOrders(id))` adds a
  declared query to the batch and answers its `SqlBatchResult<T>`, or a `SqlBatchResult` for a statement run for its
  effect. It is the declaration `db.RunAsync` runs. Optional filters, array parameters, plain row types and the checks at
  build time work as on the session.
- **A new app password secret ends in a checksum** (`Elarion.AppPasswords`, ADR-0267, spec 0108): the prefix, 43 random
  characters as before, and six characters computed from both, so a scanner for leaked secrets tells a real one from text
  that looks like one without a request. `AppPasswordSecrets.HasValidChecksum(text)` checks it; the published page gives the
  format, a pattern and the rule for other languages. Secrets issued before, and those moved over from an application's own
  store, keep working: verification does not look at the checksum. Nothing stored changes. A new secret is six characters
  longer, 54 with the default prefix, which matters only to code that expects the old length.
- **An app password names what uses it for its owner** (`Elarion.AppPasswords`,
  `Elarion.AppPasswords.AspNetCore`, ADR-0266, spec 0107). `AppPasswordCreateOptions.Holder` takes an
  `AppPasswordHolder`, a kind and an id in the application's words (`agent-session`, `build-job`). The owner stays the person
  or the service account, with the same permissions; the holder grants nothing. It is in `AppPasswordInfo` and
  `AppPasswordMatch`, and a handler reads it with `ICurrentUser.GetAppPasswordHolder()` (claims
  `elarion:app_password_holder_kind` and `elarion:app_password_holder_id`). A rotation carries it over.
  `RevokeAllAsync(userId, holder)` ends all of a holder's app passwords, `RevokeAnyAsync(holder)` whoever owns them, and
  `AppPasswordQuery.Holder` and `HolderKind` narrow the listing of all. App passwords with a holder count against
  `AppPasswords:MaxHeldPerUser` (100 by default) instead of `MaxPerUser`. The table gets two columns with version 4 of its
  stream. Create the first one with a holder once every node runs this version: an earlier node loses the holder when it
  rotates the app password.
- **A migration step waits a short time for a lock** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, spec 0106,
  ADR-0264): on PostgreSQL every step has a `lock_timeout` of two seconds by default, so a schema change that meets a
  long query during a rolling deployment no longer makes every later query on that table wait. A step that does not get
  its lock, or loses a deadlock, is rolled back and runs again after a pause, with a warning in the log; after ten runs,
  just under three minutes, the start fails with nothing applied. A statement with `CONCURRENTLY` in a `no-transaction`
  script waits without limit, and such a script that gives up before it changed anything leaves no `failed` row.
  `MigrationOptions.StepLockTimeout` changes the limit, `TimeSpan.Zero` waits without one as before, and a script sets its
  own with `SET LOCAL lock_timeout = '10s'`. A long backfill in one transaction that meets a row held for more than two
  seconds now starts over: give it a longer limit. `LockTimeout` still bounds the wait for the migration lock alone. No
  effect on SQLite.
- **Array parameters in declared queries** (`Elarion.Sql`, spec 0102, ADR-0194): a `[SqlQuery]` method takes a `T[]`,
  `List<T>`, `IReadOnlyList<T>` or `IReadOnlyCollection<T>` and binds it as one PostgreSQL array, for `id = ANY(@ids)`,
  `status <> ALL(@statuses)`, `@>`, `<@`, `&&` and `unnest(@ids, @names)`. Elements bind as single values do (typed ids,
  enums, instants, nulls of a nullable element type), the text and the prepared statement stay the same whatever the
  length, and the query is described and checked like any declared query. A nullable collection makes an optional filter,
  `(@ids IS NULL OR id = ANY(@ids))`. `IN (@ids)` is the new build error `ELSQL078`, which names what to write. SQLite
  refuses such a query with `NotSupportedException`. An interpolated `= ANY({SqlArray.Of(ids)})` with a fixed text can
  move to a declared query.
- **A web UI inside the application's executable** (new package `Elarion.AspNetCore.WebUi`, spec 0098, ADR-0259): a host
  that sets `ElarionWebUiDirectory` to its web application's build output and calls `app.MapElarionWebUi()` carries the
  files in its assembly, so a Native AOT executable copied alone serves the whole application. The build compresses them
  with Brotli and gzip once; a request gets the form its `Accept-Encoding` asks for with a strong `ETag` per form, `304`,
  `HEAD` and ranges. Files below `/assets` are immutable, all others `no-cache`; `ElarionWebUiOptions` changes both. An
  address a person opens gets `index.html`; a missing script and an unknown address below `/api`, `/rpc`, `/mcp` or
  `/.well-known` get `404`. A build without the web UI says so and goes on, a publish fails (`ELWEBUI001`). The Notebook
  sample has a web UI and ships as one file.
- **The way in to an operation: `IOperation<TRequest, TResponse>`, `IStreamOperation<TRequest, TItem>` and
  `IOperationSender`** (`Elarion.Abstractions`, `Elarion`, `Elarion.Generators`, spec 0088, ADR-0246): the generated
  registration of a handler with `[Operation]` registers it twice, with one lifetime: as `IHandler<,>`
  (`IStreamHandler<,>`), which the application resolves, and as `IOperation<,>` (`IStreamOperation<,>`), the way in a
  transport resolves. The way in is the same pipeline, stage for stage and in the same order, built a second time; its
  authorization stage checks who may call on every call, wherever it is called from, so a call it refuses is traced,
  audited and seen by the Outer slot as before. A handler without `[Operation]`, and a handler registered by hand, has
  no way in. `IOperationSender` has the signatures of `IHandlerSender` and sends through the way in, in the scope it is
  resolved from, so the scope's user is checked as the caller: the sender for a route or a middleware written by hand.
  `AddElarion` registers it; `AddElarionOperationSender()` registers it in a host composed by hand.
  `AuthorizationDecorator` and `StreamAuthorizationDecorator` take `checksCaller`, `true` unless the generator builds
  the handler's pipeline of a handler with a resource rule, so a decorator built by hand checks who may call.
- **`ELAUTH021`, request code that takes the handler in place of the way in** (`Elarion.Generators`, spec 0088 FR-021,
  FR-022): a warning where a route handler delegate (`MapGet`, `MapPost` and the other `Map*`), a controller, a
  middleware, or any code resolving from `HttpContext.RequestServices` (a delegate route, an inline middleware) takes
  `IHandlerSender`, `IHandler<,>` or `IStreamHandler<,>`: the handler checks nobody, so the request reaches it
  unchecked. What to write instead: `IOperationSender`, `IOperation<,>` or `IStreamOperation<,>`. A provider stored
  from the request services first, and a service the request code calls, are not followed; a handler, a job, an event
  consumer, an actor, a hosted service and a seed are not request code. Where the code acts for the application,
  suppress it with a reason. It fails a build under `TreatWarningsAsErrors`.
- **`ELAUTH022`, an event consumer that carries `[Operation]`** (`Elarion.Generators`, spec 0088 FR-035): an error at
  the attribute. No transport reaches an event consumer, since many consumers share one event type, so it has no way
  in. What to write instead: remove `[Operation]`; to let callers run the same work, write an operation with a request
  of its own and send it from the consumer through `IHandlerSender`.
- **`ELMOD035`, a relation name completed at run time** (`Elarion.Generators`, spec 0089 FR-017 to FR-019,
  ADR-0248): a warning where a module's SQL text, in code or in a migration script, holds only a part of a relation's
  name: beside an interpolated or a concatenated value (`$"… FROM billing.{table}"`, `"… FROM " + table`), a format
  placeholder (`{0}`, `%I`), or before a dot that leads nowhere. The build cannot read such a name, so it checks no
  read of it against the module boundary; a host that runs as the module is refused it by the database. Reported once
  per text, at its first such name; not for a value where a value stands (`WHERE id = {id}`) and not in code of no
  module. The generated `Table` of a `[SqlRecord]` in a module's text (`{Invoice.Table}`) is the table the record
  names, checked as if it were written out there: another module's private table through its record is `ELMOD020`, a
  write of it `ELMOD021`, its read surface is allowed; the `Table` of another module's record that names no table
  (`[SqlRecord]` alone) is `ELMOD035`. A concatenation in parentheses inside another is read once, as part of its text.
  It stays a warning under `TreatWarningsAsErrors`. Where the
  name is the module's own (a partition, a table per period), suppress it where it stands: in code with
  `#pragma warning disable ELMOD035` and a reason; a migration script has no pragma, so its warning is switched off for
  the project (`<NoWarn>$(NoWarn);ELMOD035</NoWarn>`).
- **`IJobContext.Id`** (`Elarion.Abstractions`): the job's id without a null check, the same in every attempt; read
  outside a job it throws with a message that says so. `JobId` stays for a handler that also runs outside a job.
- **A plain command as a workflow step** (`Elarion.Abstractions`, `Elarion.Generators`): `run.StepAsync(name, command)`
  takes an `ICommand` and answers a `Result`, so a step's command no longer needs `ICommand<TCommand, Unit>`; undo works
  in every combination of plain and typed steps. It is recorded as the step of `Unit`, so a run recorded by either form
  replays under the other.
- **A plain command is sent without `Unit`** (`Elarion.Abstractions`, `Elarion`, `Elarion.Testing`,
  `Elarion.AspNetCore`, `Elarion.Generators`): `sender.SendAsync(new ArchiveClient.Command(id), ct)` takes an `ICommand`
  whose handler answers nothing and answers a `Result`, in place of `SendAsync<ArchiveClient.Command, Unit>(…)`: on
  `IHandlerSender`, `IOperationSender`, and `ElarionTestScope.SendAsync` and `SendAsApplicationAsync`. A request that
  declares its response keeps the overload that answers its value, and every existing call compiles as before.
  `ElarionHttpResults.ToResult(Result)` answers `204` for it. `IHandlerSender` now names the request and the response it
  looked for when no handler is registered; the exception is an `InvalidOperationException` as before.
- **`ELREQ004`, a command whose handler answers a value is sent as one that answers nothing** (`Elarion.Generators`): a
  warning where a plain `ICommand` is sent alone, or is a workflow step or its undo, while the handler the build sees
  answers a value: the send finds no handler and throws at run time. What to write instead: declare the response
  (`ICommand<Command, Response>`), or name both type arguments. It fails a build under `TreatWarningsAsErrors`.
- **Durable objects: the runtime** (`Elarion.DurableObjects`, new; `Elarion.Abstractions`): a class marked
  `[DurableObject("name")]` keeps a small state per key, and its calls run one at a time across nodes, each in the
  caller's transaction or one of its own, saving the state when the method succeeds and undoing everything when it
  fails. `IDurableObjects.Get<TInterface>(key)` answers a handle; `IDurableObjectContext<TKey, TState>` offers the key,
  the state, `Clear()` and one alarm (`SetAlarm`, `ClearAlarm`, `AlarmAt`) that calls `IDurableAlarm.OnAlarmAsync`
  through a message of `Elarion.Queues`. PostgreSQL only: a host on SQLite with a durable object refuses to start. Traced and timed under
  `DurableObjectTelemetry` (source and meter `Elarion.DurableObjects`). `Elarion.Generators` writes each object's
  interface (`I{Class}`) and handle and registers it with its module; the build refuses an unusable object or method
  (`ELDUR001`, `ELDUR002`, `ELDUR004`, `ELDUR005`) and warns on a field that can change (`ELDUR003`). A host whose
  modules declare durable objects but that does not reference `Elarion.DurableObjects`, or does not run on
  PostgreSQL, refuses to start and names the object. The host references the package; a module's assembly needs
  only `Elarion.Abstractions`. See
  [Durable objects](https://elarion.wimmesberger.dev/docs/capabilities/durable-objects).
- **Workflows: a process of several commands as one method** (`Elarion.Workflows`, `Elarion.Abstractions`,
  `Elarion.Generators`, `Elarion.Testing`, ADR-0241, spec 0083, first part). `[Workflow("stacks.safeDeploy")]` on
  a class that implements `IWorkflow<TInput>` declares a workflow; its `RunAsync` sends handlers as named steps with
  `run.StepAsync(name, request)`, and each step's answer is recorded once, so a run goes on after a crash from what it
  has done. `IWorkflows.StartAsync<TWorkflow, TInput>(input, key)` starts a run in the caller's unit of work, and a
  second start with the same key answers the open run. A run is a row of its own that goes on by a message of
  `Elarion.Queues` (ADR-0275), tried ten times; an ended one is deleted after `Elarion:Workflows:SucceededRetention`
  (7 days) or `FailedRetention` (90 days). A transactional step commits its record with its writes.
  `host.Workflows.RunDueAsync()` and `AdvanceAsync(time)` advance runs in a test and fail it when the method no longer
  replays its record. A step whose handler is a `[Job]` runs as that job, with its queue, key and retries, and the run
  goes on when it ends. A run waits for a signal with a required timeout
  (`public static readonly Signal<Approval> Approved = new("approval")`, `run.WaitAsync(Approved, timeout)`,
  `IWorkflows.SignalAsync(signal, key, value)`) or for a time (`DelayAsync`, `DelayUntilAsync`), holding nothing in
  memory; a signal sent before the wait is kept. A step takes an `undo` that makes a command from its answer; a run
  that returns an error runs the undos last step first, each once, and says when one failed for good
  (`WorkflowRunInfo.UndoIncomplete`). `IWorkflows.CancelAsync(run or key, undo)` ends a waiting run at once, asks a
  running one to stop, and answers what it did. A run whose steps no longer fit the code becomes stalled
  (`WorkflowRunState.Stalled`, with its reason) instead of failing, and goes on by itself when a node of a build that
  fits starts; `workflows check` lists, before a deploy, the open runs that would stall and exits with 1. The build
  refuses a workflow method that reads the clock, makes a new `Guid` or awaits something other than its run, repeats
  a step's name or sends a constant one in a loop, waits inside `using`, `try … finally` or `lock`, or sends a request
  of its own project that has no handler: build errors `ELWF001` to `ELWF013`. The opt-in module `Workflows` has the
  operations on runs, each with its own permission in the module's permission sets; the client event `workflows.changed` tells a page about a
  run and its steps. `JobInfo.Parent` names the run a step's job belongs to. `[Schedule]` on a workflow whose input
  needs no value starts a run by the rules of a job's schedule, keyed `{workflow}.schedule` (`ELWF014` refuses one
  whose input needs a value). Advances and steps are spans under the trace that started the run, and runs, advances
  and steps are counted (`WorkflowTelemetry`, source and meter `Elarion.Workflows`). See
  [Workflows](https://elarion.wimmesberger.dev/docs/capabilities/workflows).
- **Client events per store** (`Elarion.Abstractions`, `Elarion.ClientEvents`, `Elarion.Generators`, ADR-0240, ADR-0327, spec 0085).
  `[PerStore]` on an `IClientEvent` contract (or `PerStore()` on the topic options) keeps its topic apart where one instance serves several tenants: a
  subscriber receives what was published for the store their stream was opened in (`ClientEventScope.InStore(StoreScope.In(services))`), and the server
  takes the store from the request. On one database it changes nothing. A publish to `Global` on such a topic throws, as does a store on any other topic.
  `[PerStore]` with `[AllowAnyResource]` is the build error `ELCEV004`. See
  [Client events](https://elarion.wimmesberger.dev/docs/capabilities/events/client-events#topics-per-store).
- **Durable jobs: a command handler that runs later and does not get lost** (`Elarion.Jobs`, `Elarion.Abstractions`,
  `Elarion`, `Elarion.Generators`, `Elarion.Testing`, ADR-0221, spec 0068). `[Job("invoices.sendEmail")]` on the
  handler of a command makes the command enqueueable. `IJobs.EnqueueAsync` stores it in the application's own
  PostgreSQL or SQLite database, in the caller's transaction, so the job exists exactly when the caller's data does; a
  worker in every process runs it through the handler's whole pipeline, in the tenant and under the trace that
  enqueued it. A job is a message of a [queue](https://elarion.wimmesberger.dev/docs/capabilities/queues) and a record
  that keeps what people see of it (ADR-0275). A host with a SQL database that references `Elarion.Jobs` gets the store,
  the queues and the worker from `builder.AddElarion(…)`; the tables are the migration streams `Elarion.Jobs` and
  `Elarion.Queues`.
  - **Once or at least once:** a job that runs in the command transaction is marked done in that transaction, so its
    database work takes effect exactly once; a `[NoTransaction]` job runs at least once, with the same
    `IJobContext.JobId` in every attempt.
  - **Keys and waiting jobs:** `[JobKey(scope, member)]` runs one job per key at a time, on any node.
    `WhenWaiting.Keep`, `Replace` and `Merge` (with `IMergeableJob<TSelf>`) leave one waiting job per tenant, name and
    key.
  - **Failures:** ten attempts with growing delays, or the attempts, delays and timeout of the resilience policy that
    `[Job(Retry = …)]` names; `AppError.RetryAfter(delay)` lets the handler set the next attempt. A job of a dead
    process is taken over within a minute; `OnInterrupted.Fail` ends such a job as interrupted instead.
  - **Following:** `IJobs.GetAsync`, `CancelAsync` and `RetryAsync`. Called in a tenant, they find only that tenant's
    jobs.
  - **Operating:** queues with a limit per node and across nodes (`Elarion:Queues:ByName`), retention of ended jobs
    (`Elarion:Jobs`), a span per attempt of the source `Elarion.Queues`, and the metrics `elarion.jobs.*` of the meter
    `Elarion.Jobs`.
  - **Testing:** `host.Jobs.EnqueuedAsync<TCommand>()` and `host.Jobs.RunDueAsync()` list the enqueued jobs and run
    the due ones on the test, with the test's clock.

  New diagnostics: `ELJOB001` to `ELJOB007`. See
  [Durable jobs](https://elarion.wimmesberger.dev/docs/capabilities/jobs).
- **Schedules: a job that starts by the clock, once for the whole application** (`Elarion.Jobs`,
  `Elarion.Abstractions`, `Elarion`, `Elarion.Generators`, `Elarion.Testing`, ADR-0221, spec 0069).
  `[Schedule(Cron = "0 0 8 * * *", TimeZone = "Europe/Vienna")]` or `[Schedule(Every = "15m")]` beside `[Job]` enqueues
  the job's command when its time comes. What runs is a job, with its retries, its key and its place in `IJobs`. The
  schedules are rows of the table `elarion_job_schedules`.
  - **Once, and not lost:** a time enqueues the job once, however many nodes run. Times missed while no node ran lead
    to one run. A schedule seen for the first time starts at its next cron time, or at once with `Every`.
  - **No pile-up:** a job with a schedule and without a `[JobKey]` gets its own name as key, so no two of its runs overlap. A
    run that still waits covers the times that come due meanwhile; one that waits for a retry ends as failed
    (`job.overtaken`) when the next time comes, and a new run takes its place.
  - **How late:** `IJobContext.PlannedFor` is the time the run was planned for, and for a run that covers several
    times the latest of them.
  - **Operating:** `ISchedules` lists the schedules and pauses one with a note, resumes it and runs it now. A pause
    holds on every node and across deployments; nothing is caught up after a resume.
  - **Renaming:** a job that is renamed and lists its former name in `Aliases` keeps its schedule's pause, note and
    last time, also while nodes with both names run.
  - **Configuration:** `Cron`, `TimeZone`, `Every` and `Enabled` take a placeholder (`"${Reports:Cron}"`). A changed
    value applies without a restart, and the host refuses to start with a value the build would have rejected.
  - **Tenants:** under a store per tenant a schedule runs once in each tenant's store, inside the tenant, and
    `ITenantLoop` refuses to run inside such a job.
  - **Testing:** `host.Jobs.AdvanceAsync(TimeSpan)` moves the host's `FakeTimeProvider`, starts the schedules that
    came due and runs the due jobs. `RunDueAsync` leaves schedules alone. `Elarion.Testing` therefore brings
    `Microsoft.Extensions.TimeProvider.Testing`.
  - **Retention:** the last twenty succeeded runs of a schedule are kept, whatever the retention of other jobs.

  New diagnostics: `ELJOB008` (`[Schedule]` without `[Job]`), `ELJOB009` (a schedule that cannot be used) and
  `ELJOB010` (a command that cannot be created without a value). They replace `[ScheduledJob]` (see Removed). See
  [Schedules and node timers](https://elarion.wimmesberger.dev/docs/capabilities/schedules-and-timers).
- **Node timers: a method that every process repeats for itself** (`Elarion.Abstractions`, `Elarion`,
  `Elarion.Generators`, spec 0069). `[NodeTimer("5m")]` on a method of a module's service runs it in memory on every
  node: at the start, or after `InitialDelay`, and again when the interval has passed since the end of the run before.
  Nothing is stored and a run that a crash cuts off is lost, so it suits what one process keeps for itself, such as a
  cache it refreshes. Work the application must do once is a `[Job]` with `[Schedule]`.
  - **A run:** it has a scope of its own and runs as its module's code; what it sends through `IHandlerSender` runs. A run that throws is
    logged, and the next one comes after the interval. The host needs no database.
  - **Configuration:** the interval, `InitialDelay` and `Enabled` take a placeholder. A changed value ends the current
    wait, and the host refuses to start with a value that cannot be used.
  - **Telemetry:** a span per run and the counter `elarion.node_timers.failed`, under the source and meter
    `Elarion.NodeTimers` (`NodeTimerTelemetry`).
  - **The build:** `ELJOB011` rejects a method the timer cannot call, a value it cannot read and a timer in no
    module, and points to `[Schedule]` when the interval is a cron expression.

  It replaces `[ScheduledJob(Placement = JobPlacement.EveryNode)]` (see Removed).
- **Jobs: enqueue once, and find or cancel the waiting job of a key** (`Elarion.Jobs`, `Elarion.Abstractions`,
  `Elarion.Generators`, ADR-0225, spec 0073).
  - **Once:** `JobOptions.OnceKey` adds at most one job for the same job, tenant and key, also when several nodes
    enqueue at the same moment. A repeat answers the first job's id with `EnqueueOutcome.AlreadyEnqueued` and changes
    nothing. A rollback frees the key. The key is kept with its job and ends with the job's retention. The keys are the
    table `elarion_job_once`.
  - **The waiting job of a key:** `IJobs.FindWaitingAsync<TCommand>(key)` reads it without a lock, and
    `IJobs.CancelWaitingAsync<TCommand>(key)` cancels it when the caller's unit of work commits and answers
    `Cancelled`, `Running` or `NotFound`. Nobody has to store a job's id to move or drop a deadline. Both need a job
    with `Keep`, `Replace` or `Merge` and a `[JobKey]` on a member; the build says so with `ELJOB012`.
  - `JobDescriptor` gained `KeyScope` and `KeyValueType`.

  An enqueue without a once-key sends the statements it sent before. See
  [Enqueueing once](https://elarion.wimmesberger.dev/docs/capabilities/jobs#enqueueing-once) and
  [The waiting job of a key](https://elarion.wimmesberger.dev/docs/capabilities/jobs#the-waiting-job-of-a-key).
- **Jobs: a node that cannot start a job wakes the others** (`Elarion.Jobs`, `Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  ADR-0225, spec 0073). On PostgreSQL a node that commits a due job and runs no jobs, not that queue, or has no free
  place sends a `NOTIFY` after the commit, and a node with room starts the job without waiting for its polling
  interval. Nothing has to be registered; `Elarion:Queues:WakeOtherNodes` set to `false`
  turns it off. A node that runs jobs holds one more connection of the host's pool, to listen. A lost hint costs a
  polling interval and no job. SQLite keeps polling. Since `Elarion:SeveralNodes` (see Changed) a host of several nodes sets that first. See
  [Waking other nodes](https://elarion.wimmesberger.dev/docs/capabilities/jobs#waking-other-nodes).
- **Jobs across tenants: work of the whole application runs once, in no tenant** (`Elarion.Abstractions`,
  `Elarion.Jobs`, `Elarion.Sql`, `Elarion.Generators`, ADR-0224, spec 0070). `[OwnStore]` beside `[Job]`
  on a `[NoTransaction]` handler makes the job run once and in no tenant, whatever tenant enqueued it; anything else
  is the build error `ELTEN002`. On a host with one database the job is stored without a tenant. Under a store per
  tenant the job and its schedule are kept in the application's own store (migration stream `Elarion.Jobs.Catalog`, applied by
  the migration plan), so it runs once for the application and does not depend on the state of any tenant, and
  `ITenantLoop` works inside it. There, an enqueue of such a job inside a tenant's open unit of work throws, and
  `IJobs` and `ISchedules` answer in a tenant for that tenant's jobs and in no tenant for the jobs across tenants.
  See [Jobs across tenants](https://elarion.wimmesberger.dev/docs/capabilities/jobs#jobs-across-tenants).
- **Jobs across tenants: hand a command out to every tenant, once** (`Elarion.Sql`, `Elarion.Generators`,
  ADR-0224, spec 0070). `ITenantJobs.EnqueueInEachAsync(command)` in a job across tenants enqueues the command as an
  ordinary job in every active tenant, each with its own transaction and retries. A hand-out that runs again, in a
  later attempt, after a crash or after `RetryAsync`, gives a tenant no second job while its store keeps the first. A
  tenant that fails does not stop the others; the call then throws a `TenantJobsException` that names it, and the next
  attempt completes it. The call throws outside a job across tenants, and a command with a member declared as
  `IEnumerable<T>`, `ICollection<T>` or `IReadOnlyCollection<T>` is refused: declare a list or a set. The build warns
  when a `[Job]` class loops over the tenants with `ITenantLoop` (`ELTEN003`). See
  [Handing work out to every tenant](https://elarion.wimmesberger.dev/docs/capabilities/jobs#handing-work-out-to-every-tenant).
- **The Jobs module: list, retry and cancel jobs and operate queues and schedules without writing a handler** (`Elarion.Jobs`,
  `Elarion.Abstractions`, `Elarion`, `Elarion.Generators`, ADR-0239, spec 0082). A host that references `Elarion.Jobs`
  composes the module `Jobs`, whose operations a page, a script and an agent call alike: `jobs.list` (a filter of
  name, queue, state, key and time ranges; newest first; a page by cursor), `jobs.get` (with the stored command),
  `jobs.retry`, `jobs.cancel`, `jobs.retryMany` and `jobs.cancelMany` (the list's filter, up to 1,000 jobs a call,
  counts by outcome, an empty filter refused), `jobs.queues.list`, `.pause` and `.resume`, and `jobs.schedules.list`,
  `.pause`, `.resume` and `.runNow`. **A paused queue** starts no job on any node until it is resumed, across restarts
  and deployments, while running jobs go on and enqueues are accepted; the pause is read inside the claim's own
  statement, so a claim sends no further round trip. Pausing a paused queue or schedule replaces the
  note and keeps the time of the first pause. Each
  operation requires the permission of its name, which nobody holds until the host grants it;
  `ElarionPermissionSets.Jobs.Read` and `.Operate` bundle them. **A role that holds every permission (`GrantAll`)
  holds these too.** The operations see what `IJobs` sees for the caller's tenant, are offered on the operation wire
  and over connections, become MCP tools when the host's tool selection names the module, and are recorded in the
  audit trail of a host that has one. A host that does not
  want them names `Jobs` in `[assembly: SwitchableModules]` and switches it off; a host that composes the module and
  names no SQL database is refused at start with a sentence that says so. The job stream gets versions 4 and 5 and the
  catalog stream versions 2 and 3, an index of the jobs by state and the table of paused queues; run the migrations. **`JobState`, `EnqueueOutcome`,
  `JobCancelOutcome`, `JobRetryOutcome`, `CancelWaitingOutcome` and `ErrorKind` are now written to JSON by their
  member names** (`"state": "Failed"`), also in an application's own answers that carry them; a number is still read.
  See
  [Operating jobs](https://elarion.wimmesberger.dev/docs/capabilities/operating-jobs).
- **A job postponed by a busy service** (`Elarion.Jobs`, `Elarion.Abstractions`, `Elarion`, `Elarion.Generators`,
  `Elarion.Testing`, ADR-0252, spec 0092). `AppError.RetryAfter(delay, message)` makes the job wait without using up
  one of its attempts. `[Job(MaxPostponed = "3d")]` limits how long a job may wait this way in all, one day by default;
  past it the job ends as failed with `job.postponed_too_long` (new diagnostic `ELJOB015` for a value that cannot be
  used). With `holdQueue: true` no node starts a job of the queue until the delay has passed; the hold ends by itself,
  and `jobs.queues.resume` ends it earlier. `JobInfo.Postponement`, `heldUntil` and `holdReason` in `jobs.queues.list`,
  `postponed` in `jobs.changed`, the operator page and `jobs status` show both; `elarion.jobs.postponed` counts such
  attempts, which `elarion.jobs.retried` leaves out; `TestJobRun.Postponed` tells one from a failure. A
  postponed start is no attempt in `JobInfo.Attempts` and `IJobContext.Attempt` either. See
  [When another system is busy](https://elarion.wimmesberger.dev/docs/capabilities/jobs#when-another-system-is-busy).
- **Following a job: the client event `jobs.changed`** (`Elarion.Jobs`, `Elarion.Schema`,
  `@swimmesberger/elarion-client-generator`, spec 0082). Every change of a job's state and every stored progress
  sends a per-tenant client event after the change commits, with the job's id, name, queue, state, attempts, progress
  and end time and never its key, last error, command or saved state. Each node merges the changes of a quarter of a
  second and sends one `{readAgain: true}` in place of more than 50 jobs; the job never waits for it. The operator
  page follows it. `Elarion.Jobs` now references `Elarion.ClientEvents`. A module's exported schema holds only the
  client-event topics that module owns: the generated registration names it with the new
  `ClientEventsBuilder.ForModule`, and the manifest entry carries it as `Module`; and the TypeScript client generator's events client compiles under
  `exactOptionalPropertyTypes`. See
  [Operating jobs](https://elarion.wimmesberger.dev/docs/capabilities/operating-jobs#following-a-job).
- **A page for operating jobs ships in `Elarion.Jobs`** (`Elarion.Jobs`, `Elarion`, spec 0082). The package carries
  the Jobs module's UI package, `@swimmesberger/elarion-jobs`, as static web assets: the jobs with the filter of
  `jobs.list`, a job with its stored command and saved state, changes to many jobs after a confirmation that shows
  their number, queues and schedules. A host mounts it with `...jobs(rootRoute)` and its labels, and grants it with
  the module's permission sets; a control is offered only to a user who holds the permission of its operation.
  `jobs.retryMany` and `jobs.cancelMany` take `countOnly`, which changes nothing and answers `matched`; **their
  answers gain the required member `matched`**. A project that imports Elarion's build targets in its own body now
  gets the stamp of its UI package below `obj/<configuration>/`. See
  [Operating jobs](https://elarion.wimmesberger.dev/docs/capabilities/operating-jobs#the-page).
- **One job type for several tiers: the queue chosen at enqueue, and a priority among queues**
  (`Elarion.Abstractions`, `Elarion.Jobs`, `Elarion.Sql`, `Elarion.Generators`, spec 0084).
  `[Job(…, OtherQueues = ["ocr-premium"])]` declares further queues a job may wait in, and
  `JobOptions.Queue` names one at the enqueue (`TenantJobsOptions.Queue` for a hand-out to every tenant). A queue the
  job does not declare is refused before anything is stored, and by the build where it is a constant (`ELJOB013`).
  `Elarion:Queues:ByName:{name}:Priority` orders the queues of a node: the highest is offered the free places first, a
  queue below gets what is left, and a `PerNode` limit on the higher queue keeps a share for the others. A queue below
  can wait for as long as the one above has due work. Without a priority the queues take turns (see the weights below),
  and a claim sends no further statement. `jobs.queues.list` answers each queue's priority. No migration. See
  [A priority among queues](https://elarion.wimmesberger.dev/docs/capabilities/jobs#a-priority-among-queues).
- **A weight among the queues of one priority** (`Elarion.Jobs`, ADR-0253, spec 0093).
  `Elarion:Queues:ByName:{name}:Weight`, or `QueueOptions.Weight` in code, is a whole number from 1 to 1000, 1 by
  default. While several queues of one priority have due work, a node starts their jobs in proportion to their weights:
  with 1, 3 and 8, of every 12 starts. A queue that is alone uses every place, none starves, and a queue without work
  saves nothing up. A weight shares starts, not running time. Queues without a weight now take turns by start, no
  longer by poll, so an empty queue's turns no longer all go to the queue after it, and the free places of one claim are
  split among the queues. A claim writes all its starts in one statement and reads each queue at most once.
  `jobs.queues.list` and the queues page answer each queue's weight. No migration. See
  [A weight among the queues of one priority](https://elarion.wimmesberger.dev/docs/capabilities/jobs#a-weight-among-the-queues-of-one-priority).
- **Long jobs report their progress and go on where they stopped** (`Elarion.Abstractions`, `Elarion.Jobs`,
  spec 0082). `IJobContext.ReportAsync(percent, text)` stores how far a running job is; every node answers it in
  `JobInfo.Progress`, and so do `jobs.get` and `jobs.list`. It writes at most once in two seconds however often it is
  called, outside the job's transaction, so the progress stays when an attempt fails. `SaveAsync(state)` keeps one
  value of at most 64 KB for the job, and `LoadAsync<T>()` answers it after a failure, after a takeover when the
  process died, and after an operator's retry; saved inside a step's transaction, the cursor commits with the step's
  work. `jobs.get` answers the saved state beside the stored command. A new command under `WhenWaiting.Replace` or
  `Merge` clears state and progress. Outside a job the three calls do nothing. See
  [Long jobs](https://elarion.wimmesberger.dev/docs/capabilities/jobs#long-jobs-progress-and-saved-state).
- **`jobs status`: a deployment asks the job store what waits before it rolls out** (`Elarion.Jobs`,
  `Elarion.Abstractions`, spec 0082). `dotnet run -- jobs status` lists every queue with its waiting, running, failed
  and interrupted jobs, its oldest overdue job and its pause, the schedules with their next time, and every stored
  job name the build does not know. It exits with 1 when a job of such a name waits or runs, because no worker of the
  build would start it, and so stops a pipeline that removed or renamed a job without an alias. It reads only and
  starts no worker, covers every store under a store per tenant, and writes one JSON document with `--json`.
  `ElarionCommandContext` gets `Error`, standard error under the entry, for a command's diagnostics. See the
  [command reference](https://elarion.wimmesberger.dev/docs/reference/commands#jobs-status).
- **`[Auditable(RequiresTrail = false)]`: audited where the host keeps a trail** (`Elarion.Abstractions`, `Elarion`,
  `Elarion.Generators`, ADR-0239). A handler with it is recorded in a host with an audit trail and runs unrecorded in
  a host without one, which is not refused at start for it (`ElarionCapabilityUse.IsOptional`). It is for the
  operations of a module that a package ships; an application's own `[Auditable]` handlers still require a trail.
- **A part of a blob is read without the rest, and file downloads can be resumed** (`Elarion.Abstractions`,
  `Elarion.Blobs`, `Elarion.Blobs.PostgreSql`, `Elarion.Blobs.Azure`, `Elarion.AspNetCore`,
  `Elarion.Blobs.AspNetCore`, ADR-0257, spec 0096).
  `blobs.OpenReadAsync(blobRef, new BlobReadOptions { Offset = …, Length = … }, ct)` opens the bytes from an offset on,
  up to a length; `BlobDownload.Range` says which ones it holds, and its metadata still describes the whole blob. Every
  store answers alike at the edges: a part is cut at the end of the blob, and one past the end is empty. PostgreSQL
  cuts the part out in the server: reading 4 KiB from the middle of a 512 MiB blob sends 4.6 KiB and reads 2 of its
  67,584 content pages.
  `blobs.ToStreamedFileAsync(blobRef, ct)` makes a blob the response of an `[HttpEndpoint]` handler or of an endpoint
  the host maps, and `ElarionStreamedFile.FromRanges(open, contentType, length)` does it for any content that can be
  opened at a byte. Such a file answers one `Range` with `206` and opens only that part, an unsatisfiable one with
  `416`, `If-None-Match` with `304`, and the whole file with `Content-Length`, `Accept-Ranges` and the blob's SHA-256 as
  its `ETag`. `If-Range` gives the rest only of exactly the version the client has. Several ranges in one request are
  answered with the whole file. `MapElarionBlobDownloads()` answers the same way, after the same ownership checks. See
  [Reading a part of a blob](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#reading-a-part-of-a-blob)
  and [Ranges and resumed downloads](https://elarion.wimmesberger.dev/docs/capabilities/transports/http-endpoints#ranges-and-resumed-downloads).
- **Content is refused before it is visible when it does not have the hash you expect** (`Elarion.Blobs`,
  `Elarion.Blobs.PostgreSql`, `Elarion.Blobs.Azure`, ADR-0258, spec 0097). `BlobUploadRequest.ExpectedContentSha256` and
  `StagedUploadCompletion.ExpectedContentSha256` take the SHA-256 as 64 hexadecimal characters. Other content fails with
  a `BlobDigestMismatchException` that carries both hashes. Nothing appears under the name, a blob already there stays as
  it was, also when you catch the exception in your own unit of work and commit, and a staged upload is kept, to be
  completed with the right hash or deleted. See
  [Expecting a hash](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#expecting-a-hash).
- **A staged upload may get its place when it completes** (`Elarion.Blobs`, `Elarion.Blobs.PostgreSql`,
  `Elarion.Blobs.Azure`, ADR-0258, spec 0097). `StagedUploadCompletion` has `Container` and `Name`, which count over those
  of the creation, where both are optional now, and `BlobState`, which makes the blob permanent at once. PostgreSQL writes
  no content again, whatever the place is. Version 3 of the `Elarion.Blobs.StagedUploads` migration stream runs at the
  next start and rewrites no row. See
  [Completing a staged upload yourself](https://elarion.wimmesberger.dev/docs/capabilities/blob-uploads#completing-a-staged-upload-yourself).
- **`IBlobStore.CopyAsync` and `MoveAsync`: a blob is copied or moved inside its store** (`Elarion.Blobs`,
  `Elarion.Blobs.PostgreSql`, `Elarion.Blobs.Azure`, ADR-0258, spec 0097), also into another container, without its
  bytes passing through the application. The content, its type, its size and its recorded hash come along; state, expiry
  and owner are those the `BlobTarget` states: committed and without an owner unless you say otherwise. In PostgreSQL a
  move hands the content rows over, so 512 MiB move in about 10 ms, and a copy duplicates them inside the server. Both
  join the unit of work there. Azure has limits of its own. See
  [Copying and moving](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#copying-and-moving).
- **`Result.Success(value)` infers the result type, so a stream handler returns its sequence without naming it**
  (`Elarion.Abstractions`). `Result.Success(Rows(ct))` is `Result<IAsyncEnumerable<Row>>`. C# applies no user-defined
  conversion from an interface type, so `return Rows(ct);` does not compile, and a handler wrote
  `Result<IAsyncEnumerable<Row>>.Success(…)`, often inside `ValueTask.FromResult<…>`. The stream handler contract is
  unchanged. The published example is now an `async` `HandleAsync` that returns an `AppError` directly and its items
  from a local iterator function. See
  [The handler contract](https://elarion.wimmesberger.dev/docs/capabilities/transports/server-streaming#the-handler-contract).
- **Sort keys known only at run time: a sort map declares key families a request binds** (`Elarion.Sql`, `Elarion.Schema`, `@swimmesberger/elarion-client-generator`, ADR-0122, spec 0087).
  `SortMapBuilder<T>.AddFamily("field:")` and `SqlSortMapBuilder<T>.AddFamily` declare a prefix next to the keys, with
  tiebreakers of its own; `SortMap<T>.WithFamily(prefix, resolver)` and `SqlSortMap<T>.WithFamily` return a map with a
  resolver bound for one request, which answers what a name orders by (`SortKeySelector<T>.By(selector, SortNulls.Last)`
  on EF Core, a sortable column on the SQL session) or `null`. A family key follows the sort grammar: it combines with
  declared keys, counts towards the cap, takes `+` and `-`, and is refused with `paging.sort_key_unknown` when its name
  is unknown or its family is not bound. `SortNulls.First`/`Last` place rows without a value at one end in both
  directions. A keyset cursor read under a family key is refused under another. The schema exports
  `methods.{method}.sortKeyFamilies` and the generated client `rpcSortKeyFamilies`; a map without a family exports what
  it exported before, and existing cursors stay valid. `SortRefusal` gains `KeyFamilies`, and the default refusal
  message names each family as `prefix*`. See
  [Sort keys known only at run time](https://elarion.wimmesberger.dev/docs/capabilities/pagination#sort-keys-known-only-at-run-time).
- **`JsonMember`: a member of a `jsonb` column read as text, a number, a date or a Boolean, on PostgreSQL and in memory
  alike** (`Elarion.EntityFrameworkCore`, ADR-0122, spec 0087). `JsonMember.Text`, `Number`, `Date` and `Boolean` take
  the JSON text an entity holds for a `jsonb` column and the name of a top-level member; a call is an ordinary
  expression in an order, a filter or a projection. `UseElarionJsonMembers()` on the context's options translates the
  calls for PostgreSQL with a test before every cast, so a value that does not read as the type is `NULL` and never
  fails the query; the methods' bodies keep the same rules, so a unit test without a database answers alike. A number
  reads up to 28 digits, a date as `yyyy-MM-dd`, a Boolean as `true` or `false`, and native JSON numbers and Booleans
  read too. Another relational provider, and a column that is not `jsonb`, are refused by name. See
  [Reading a member of a JSON column](https://elarion.wimmesberger.dev/docs/capabilities/entity-framework#reading-a-member-of-a-json-column).
- **The generated client reads `const`, so a polymorphic record is a discriminated union**
  (`@swimmesberger/elarion-client-generator`, ADR-0122, spec 0087). A schema node with `const` is that literal in
  TypeScript and `z.literal` in Zod. A record with `[JsonPolymorphic]` and `[JsonDerivedType]` cases now generates a
  union the discriminator narrows and a Zod union that refuses a value of no case; before, the discriminator was
  `unknown` and cases of the same shape collapsed into one. See
  [A value whose type is chosen at run time](https://elarion.wimmesberger.dev/docs/capabilities/serialization#a-value-whose-type-is-chosen-at-run-time).
- **The `Elarion` package carries the skill for coding agents** (`Elarion`, ADR-0242). `skills/elarion/SKILL.md` teaches
  an agent to build on the framework and matches the package's version. `dotnet-package-skills install`, Microsoft's
  prerelease tool, copies it into the repository's `.agents/skills`; run it again after an upgrade.
- **HTTP APIs: a named set of `[HttpEndpoint]` routes the host maps under a prefix of its own** (`Elarion.Abstractions`,
  `Elarion.AspNetCore`, `Elarion.AspNetCore.OpenApi`, `Elarion.Generators`, ADR-0233, spec 0076). `[HttpApi("public")]`
  on a module class or a handler puts its routes into the HTTP API `public`; `app.MapElarionHttpApi("public",
  "/api/v1")` maps them and returns the group for the API's policy, rate limit or CORS, and `MapElarion` no longer maps
  them. A module's `ConfigureEndpointGroup` hook applies inside the API's group, and the handler pipeline's
  authorization still runs behind it. A declared HTTP API the host does not map fails the start, as does mapping a name
  no handler declares. With `Elarion.AspNetCore.OpenApi`, each HTTP API has its own document at `/openapi/{name}.json`
  and the default document leaves its routes out; a name equal to the default document's fails the start. The exported
  schema writes the mapped route, so the generated client calls the prefixed URL. New diagnostics `ELHTTP012` (invalid
  name) and `ELHTTP013` (`[HttpApi]` on a class without routes); `ELHTTP002` now reports a duplicate route within one
  HTTP API. A host without `[HttpApi]` maps and documents its routes as before.
- **The OpenAPI document says how each operation authenticates** (`Elarion.AspNetCore.OpenApi`, `Elarion.Abstractions`,
  `Elarion.AspNetCore`, `Elarion.Generators`, `Elarion.AppPasswords.AspNetCore`, `Elarion.AspNetCore.ProxyIdentity`,
  ADR-0238, spec 0075). Each operation gets the security requirement that decides it: `[]` on a route that allows
  anonymous callers, one alternative per authentication scheme on a route that carries authorization metadata or whose
  handler requires a caller, none otherwise. The schemes are the ones the route's policy names, or the default
  authenticate scheme, and `components.securitySchemes` lists each one an operation uses: the cookie handler as an API
  key in its cookie, the bearer-token handler as HTTP bearer, the JWT bearer handler as HTTP bearer with format `JWT`,
  app passwords as HTTP Basic; the proxy identity schemes are left out, since no client sends their credential. A host
  describes any other scheme with the new `AuthenticationSchemeDescription`, registered as a singleton; an undescribed
  scheme is left out with a warning that names it. Requirements list no scopes. A host that added security with a
  document transformer of its own may now see it twice; remove its transformer, or keep it and describe its schemes.
  Rebuild an assembly with `[HttpEndpoint]` handlers: its routes now carry their handler's requirement.
- **API tokens: an app password a script sends as a Bearer token, cut to the permissions it names**
  (`Elarion.AppPasswords`, `Elarion.AppPasswords.AspNetCore`, ADR-0237, spec 0081).
  `AppPasswordScope.Api(…)` names permissions and permission sets; creating one checks the names against the
  permission catalog and fails with `app_password.unknown_permission` for a name no enabled module declares.
  `AddElarionApiTokenAuthentication` adds the scheme `ElarionApiToken`, which reads `Authorization: Bearer`, accepts
  only the `api` scope, answers `401` with `WWW-Authenticate: Bearer`, and with `ForwardWithoutCredentialTo` hands
  every request without a Bearer token to the browser's scheme. The caller holds a permission only when its user holds
  it and the token names it, and reaches only operations that require a permission. The app-password scheme never
  accepts an API token, and an API token never reaches the DAV routes. The OpenAPI document lists the scheme as HTTP
  bearer.
- **Every app password may expire** (`Elarion.AppPasswords`, spec 0081). `CreateAsync(userId, name, scope,
  new AppPasswordCreateOptions { ExpiresAt = … })`; verification refuses an expired password whatever its scope, the
  listing, the match and the record carry `ExpiresAt`, and creating a password removes the user's expired ones first,
  so they do not count toward `MaxPerUser`. The PostgreSQL store's migration stream gains version 2: the column
  `expires_at`, and `scope` widened to 2000 characters for API scopes. Existing passwords get no expiry.
- **Service accounts: a machine signs in as itself, not as a person** (`Elarion.AppPasswords`, `Elarion.AppPasswords.AspNetCore`, ADR-0256, spec 0094). `IServiceAccounts` creates,
  changes, lists, disables, enables and deletes accounts with a name, a description and roles; an app password belongs to
  an `AppPasswordOwner`, a person or a service account. The schemes sign an account in with its id, name and roles without
  code of the host (`OnCreateServiceAccountPrincipal` replaces that), and `ICurrentUser.IsServiceAccount()` tells it from a
  person. Disabling an account refuses its app passwords from the next request on. `IAppPasswords.ListAllAsync` and
  `RevokeAnyAsync` let an administrator see and revoke the app passwords of everyone. The PostgreSQL store's migration
  stream gains version 3: the table `elarion_service_accounts` and four columns on `elarion_app_passwords`. Existing app
  passwords stay valid, as people's. See
  [Service accounts](https://elarion.wimmesberger.dev/docs/capabilities/app-passwords#service-accounts).
- **An app password is replaced without a gap** (`Elarion.AppPasswords`, ADR-0256, spec 0094). `IAppPasswords.RotateAsync`
  returns a successor with the same name, scope and lifetime, while the old secret keeps working for
  `AppPasswords:RotationOverlap` (24 hours by default) or the overlap the call names; an overlap of zero ends it at once,
  with every one it replaced. The listing shows for each what replaced it, until when it works and when it was last used.
- **API tokens over HTTP Basic, in a named header, and with scopes of the application**
  (`Elarion.AppPasswords.AspNetCore`, ADR-0256, spec 0094). `ApiTokenAuthenticationOptions.AcceptBasic` reads a token from
  the Basic password, `TokenHeaders` from headers such as `X-Api-Key`; both are off by default, and a calendar app's
  password or a feed token is refused however it is sent. `AcceptScope(name, check)` accepts tokens of an
  `AppPasswordScope.Application(name, argument)` the application's check admits, under a permission ceiling of what the
  check names, or of nothing (`PermissionCeiling.Nothing`). `Events.OnChallenge` changes the `WWW-Authenticate` challenges
  of a `401` on both schemes, and Elarion writes and quotes them.
- **A permission ceiling any authentication scheme can set** (`Elarion.Abstractions`, `Elarion`, ADR-0237). A principal
  with `elarion:permission-ceiling` claims (`PermissionCeiling.ClaimType`) holds a permission only when its user holds
  it and a claim names it or a permission set that contains it: in the gate, `[VisibleWith]`, the client snapshot,
  `IPermissionChecker` and `ICurrentUser.HoldsPermission`. `AddElarionAuthorization` registers the checker cut to the
  ceiling over the host's own or the default, so a host checker that grants more is cut too, and a caller with a
  ceiling is refused by an operation that requires no permission. `IPermissionGrants.SetContains` expands a set; its
  default knows no set, so another implementation admits less, never more.
- **A sealed audit trail: a change to the audit table shows** (`Elarion.Auditing`, `Elarion.Abstractions`,
  ADR-0229, spec 0072). `AddElarionAuditSealing(seals => seals.SignWith(keyId, key))` starts a worker that gathers the
  records written since the last seal into an audit seal, every minute by default: the count and a SHA-256 digest of
  its records and the signature of the seal before it, signed with HMAC-SHA-256 and a key the host takes from its
  configuration, never from the database. `IAuditTrailVerifier.VerifyAsync` finds a sealed record that was changed,
  removed or added and a seal that was changed, forged or removed, and answers the records not sealed yet and the
  newest seal. `VerifyWith(keyId, key)` keeps seals of a retired key verifiable; an `IAuditSealSigner` registered
  first signs in a key management service instead. With `RetainFor` set, the purge on a sealed trail removes whole
  seals and records the purge in the chain. Opt-in and PostgreSQL only: the column `seal_no` and the table
  `elarion_audit_seals` come from the migration stream `Elarion.Auditing.Sealing`, which only a host that seals
  registers. A host that seals without a key does not start. A record is not protected before its seal, and sealing
  does not defend against whoever holds the key. See
  [Sealing the trail](https://elarion.wimmesberger.dev/docs/concepts/auditing#sealing-the-trail).
- **`[ElarionAuditDefaults(Reads = true)]`: audit every read of an assembly or a module** (`Elarion.Abstractions`,
  `Elarion.Generators`, ADR-0228, spec 0071). The defaults then also cover every handler in scope that is not a
  command: queries, and handlers whose request is neither an `ICommand` nor an `IQuery`. Without `Reads` the defaults
  cover commands only, as before. Reads are audited where the assembly's or the module's declaration says so;
  `[Auditable(Enabled = false)]` keeps one handler out, and event consumers are never covered. See
  [Auditing reads](https://elarion.wimmesberger.dev/docs/concepts/auditing#auditing-reads).
- **Permission sets: a module bundles its permissions per task, the host grants the sets to its roles**
  (`Elarion.Abstractions`, `Elarion`, `Elarion.Generators`, `Elarion.Schema`, `Elarion.Testing`, ADR-0217, spec 0064).
  `[PermissionSet("bookTime", "Book time", Description = …, Permissions = […])]` on a module class declares a set with
  the id `{module}:{name}` (`timeTracking:bookTime`). `Grant(role, …)` and `GrantToAuthenticated(…)` take set ids mixed
  with permissions, through the generated `ElarionPermissionSets.<Module>.<Name>`; the default checker expands a set as
  the running module declares it, once when the container is built. A grant of a set no composed module declares
  refuses the start, unless configuration switches the set's module off; a set id in a permission claim grants nothing.
  `IPermissionCatalog.PermissionSets` and `PermissionCatalogModule.PermissionSets` list the sets, the module schema
  lists them under `capabilities.permissionSets`, and the generated client leaves them out. New diagnostics:
  `ELAUTH012` (a set lists a permission its module does not declare), `ELAUTH013` (an invalid, empty or duplicate set,
  or one off a module class), `ELAUTH014` (warning: a permission in none of its module's sets), `ELAUTH015` (warning: a
  module's handler requires a role) and `ELAUTH016` (a permission name with a colon). `ElarionGrantSnapshot` in
  `Elarion.Testing` compares the effective permissions of every role the host grants to with a committed
  `elarion-grants.json`, and rewrites it and fails, naming what each role gained and lost.
- **`[WrittenBy("Companies")]`: one module writes a shared entity** (`Elarion.Abstractions`, ADR-0107, spec 0067). Every
  module still reads and joins the entity; the build warns about a write in another module (`ELMOD032`), in code under
  no module such as a static helper (`ELMOD033`), and about an attribute that names no writer (`ELMOD034`). It does not
  see a method of the entity that changes it, nor SQL text. Opt-in per entity.
- **`[RequestLimits(MaxBytes = …)]`: the largest request body, declared on the handler** (`Elarion.Abstractions`,
  `Elarion.AspNetCore`, ADR-0220, spec 0066). The generated `[HttpEndpoint]` mapping and the operation wire answer a
  larger body with `413` and `request.too_large` (`RequestTooLargeData`) before the handler runs, and take one above the
  server's or the multipart form's default when the declared limit is higher. No ASP.NET reference is needed, so it
  replaces a `[ModuleEndpoints]` hook that added `RequestSizeLimitAttribute`. The schema and the generated client carry
  `maxRequestBytes`; `ELHTTP010` and `ELHTTP011` report a declaration that limits nothing.
- **A typed client for operations carried by their route alone** (`Elarion.Abstractions`, `Elarion.AspNetCore`,
  `Elarion.Schema`, `Elarion.AspNetCore.SchemaGeneration`, `@swimmesberger/elarion-client-generator`, ADR-0219, spec
  0065). The exported schema lists the `[HttpEndpoint]` operations the operation wire does not carry
  (`[Operation(Transports = OperationTransports.None)]`, or one that answers a file) in an `endpoints` block, with
  their request, limits, declared errors, requirements and the route the application maps, and the generator writes
  `http-client.ts`: `createHttpApi().banking.exportStatements({ ids, format })` answers a `File`. The operation wire,
  MCP and connections do not carry them. Regenerate the schema and the client to get the file; a schema without
  such endpoints does not change. An export in code passes `HttpEndpoints = HttpEndpointContracts.Read(app)`. Two such
  operations with one client name are reported as `ELHTTP009`.
- **`ELAUTH011`: a rule that cannot be inverted is reported at build time** (`Elarion.EntityFrameworkCore`, spec 0061). A rule
  passed to `WhereAuthorizedFor` or `WhereAuthorizedForAll` that contains `QueryAuthorizers.From`,
  `QueryAuthorizers.When` or an authorizer type without `IPrincipalQueryAuthorizer<T>` is a warning on the call,
  naming the part, wherever in the application's source the rule is composed; before, the call only threw
  `NotSupportedException` the first time it ran. A test that asserts that refusal suppresses the warning.
- **An agent session's access mode** (`Elarion.Abstractions`, `Elarion.Agents`, `Elarion.Agents.Copilot`, ADR-0212, spec 0058). A session is read-only or read/write, and its owner chooses with
  `agents.sessions.setAccessMode` under the most its agent allows: `AccessMode(highest, initial)` on the agent's
  definition, read-only for both unless configured. Read-only runs the application's queries and the remote MCP tools
  that declare `readOnlyHint` or that the agent lists with `ReadOnlyMcpTools`; a command is refused when it would run,
  also after an approval or decision it waited for if the owner switched meanwhile, and the model reads
  `agents.no_write_access`. A read-only turn is offered only queries. Read/write changes nothing about approvals. The
  mode is kept with the session (`AgentSession.AccessMode`, `IAgentSessionStore.SetAccessModeAsync`; the PostgreSQL
  store adds `access_mode` in version 2 of its migration stream) and returned in a session's view with
  `maxAccessMode`. An agent defined without `AccessMode` now only reads: add `.AccessMode(AgentAccessMode.ReadWrite,
  …)` to let its users allow commands.
- **BREAKING: the agent turn speaks AG-UI** (`Elarion.Agents`, `Elarion.Agents.Copilot`, `Elarion.AspNetCore`,
  ADR-0211, spec 0058). `RunAgent` takes an AG-UI 1.0 `RunAgentInput` (the `threadId` is the session id) and streams
  AG-UI events, so any AG-UI client drives an agent; it replaces the streamed turn `RunAgentTurn` and its items.
  Approvals, decisions and questions are interrupts the next run resumes: `tool_call` with the call's arguments and
  preview, `elarion:decision` with the options in its `responseSchema`, and `input_required` for the model's
  `ask_user` and an MCP server's elicitation, on by default (`WithoutQuestions()` turns them off). The server owns the
  conversation: only the newest user message is taken, and a client's assistant and tool messages, client tools,
  context and state have no effect. A resume must answer every open interrupt and is checked whole; `editedArgs` is
  refused. A call that waited for an interrupt runs with the principal of the request that resumed it, so a right
  the user lost meanwhile no longer counts. A turn waiting for its interrupts is held by `AgentRuns`, bounded by `MaxTurnsPerUser` (5) and cancelled
  when an interrupt is open for `InterruptTimeout` (10 minutes) or the host stops. `TOOL_CALL_RESULT` carries what the
  model received, `RUN_FINISHED` and `RUN_ERROR` carry the token usage, and `agents.sessions.get` returns a session's
  messages and open interrupts for a reload. Protocol misuse ends a run with an `agui.*` code. `ElarionHttpResults
  .ToStreamResult(request, SseKeepAlive.Comment)` keeps a stream alive with an SSE comment instead of an event.
  To move: map the run endpoint (`AgentRunRequest`, `SseKeepAlive.Comment`) in place of the turn endpoint and use an
  AG-UI client; answer approvals by resuming the run instead of calling `agents.approvals.answer`, which is removed;
  rename `ApprovalTimeout` to `InterruptTimeout`. An unanswered approval no longer answers the model
  `approval.unavailable`: the turn is cancelled.
- **A module names the database it is written for** (`Elarion.Abstractions`, `Elarion`, `Elarion.Templates`,
  ADR-0209, spec 0060). `[AppModule(…, Database = ElarionDatabaseKind.PostgreSql)]` says which database a module's
  stores and migration stream are written in, and a host on another SQL database refuses to start before anything
  migrates: `Module AiGateway is written for PostgreSQL, and the host's database is SQLite: compose it into a host on
  PostgreSQL.` A module written for several databases declares a module part per database,
  `[ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Suite.TimeTracking.Sqlite")]`, which implements an `internal`
  `[RequiredPort]` the module declares beside its module class and carries that database's scripts; the generators
  grant each declared part the module's internals (`InternalsVisibleTo`, by public key for a strong-named module). A
  host on a SQL database refuses to start, in one sentence for the module, without the part for its database
  (`Module TimeTracking's part for SQLite is not referenced: reference Suite.TimeTracking.Sqlite.`), with the part for
  another or parts for two, when the module has no part for its database, and when the part's version is not the
  module's, since a part built against another version of the module's internal store would fail at run time. The
  module's internal store is then not said as an unprovided port. Declarations that are not one part per SQL database
  are `ELMOD031`. The database is a host requirement of a new kind, `ElarionHostRequirementKind.Database`, listed by
  `ElarionHostRequirements` for a module that is switched off too, since its migrations run either way, and the
  composition document names it on each module and part (`"database"`, `"databaseParts"`). A host on `UseInMemory()` is not refused, and a module that names no database
  composes as before. `dotnet new elarion-module` names PostgreSQL, so its README's host requirements list the
  database. A port may now be `internal` in the assembly that declares its `[AppModule]` (no `ELMOD017`): the module's
  own registrations require it, inside its switch, and the composition document lists it from the registrations.
- **An application module's UI package** (`@swimmesberger/elarion-contributions`,
  `@swimmesberger/elarion-ui-headless`, `Elarion.AspNetCore.SchemaGeneration`, `Elarion.Templates`, ADR-0214,
  spec 0062). An application module can keep its user interface in `web/` inside its module folder, as a UI package
  in the shape a packaged module's has, calling only its own module's operations through a client generated from its
  module's schema. The schema export writes each UI package's schema in the host's one run: `--ui-package <folder>`
  (repeatable), or an `ElarionUiPackage` item (a `package.json` or a folder), writes the schema of the module the
  folder's marker `"elarion": { "module": … }` names to `<folder>/rpc-schema.json`, and fails naming the folder when
  the marker is missing or the module has no operation on the wire. `ShellLink` and the shell's `navigate` take
  `module` and `params` (`ShellNavigationTarget`, `ShellNavigateOptions`): with a module, `to` is relative to that
  module's routes (`~/$clientId`) and resolves against where the application mounted it, so a module's link
  component leads to its page wherever the application hangs it; `createRouterNavigation(router)` reads the mounts
  from the router, and the default navigation, which knows none, throws for a link that names a module.
  `resolveModuleLink(to, { module, params }, mounts)` does the resolution and throws for a module that is not mounted
  or a param without a value. `createRouteFactoryGuards<V>()` of `/tanstack-router` is the route guard for a route
  factory: its `redirectUnless` accepts any `beforeLoad` context, reads `context.caps`, and redirects without a
  snapshot, saying so once in development. `MergeVocabularies<[A, B]>` merges the vocabularies of the modules a UI
  package gates on, axis by axis. `elarionUiModules()` fails the build on a relative import from one UI module's folder
  into another's and on an import of a UI module's package that the importer's `package.json` does not declare
  (`checkImports: false` turns both off; `createImportCheck` is the check). The item template
  `dotnet new elarion-ui-package --name Invoicing -o Modules/Invoicing/web` creates the package: the marker, `exports`
  to its sources, a `composite` configuration with `bundler` resolution, its client over the shell's transport, its
  kit and factory guard, its labels and its route factory. The module template's UI package entry exports its
  vocabulary constants and `ModuleVocabulary`. The new props and options are optional; existing calls are unchanged.
- **A packaged module's UI package travels in its NuGet package** (`Elarion`, `Elarion.AspNetCore`,
  `Elarion.AspNetCore.SchemaGeneration`, `Elarion.Templates`, ADR-0215, spec 0063). An application references a
  packaged module, backend and user interface, with one package reference in its host and one dependency line in its
  web application, and the two halves cannot differ in version. A module project that declares
  `<Sdk Name="Microsoft.NET.Sdk.StaticWebAssets" />` and names its UI package with
  `<ElarionUiPackage Include="../../web/package.json" />` packs it as static web assets, in a Razor class library's
  layout: `staticwebassets/elarion-ui/` with `package.json` (with the NuGet package's version, without `scripts` and
  `devDependencies`), `rpc-schema.json` and `dist/`. A pack whose build found nothing in `dist/` fails and says to build
  the UI package first, unless the project is not packable; a library that names a UI package without the SDK fails its build and names the line to add. A
  web host that references the package and sets
  `<ElarionUiPackagesDirectory>../MyApp.Web/.elarion/ui-packages/</ElarionUiPackagesDirectory>` copies the UI package
  to `<folder>/<PackageId>/` in its build (target `ElarionUiPackages`, alone with
  `dotnet msbuild -restore -t:ElarionUiPackages`), and the web application depends on the copy with
  `"@acme/time-tracking": "file:.elarion/ui-packages/Acme.TimeTracking"` and git-ignores `.elarion/`; build the host
  before the web application's `npm ci`. The folder belongs to the build: files the packages no longer carry are
  deleted, and a folder with files the build did not copy is refused. A module referenced as a project is not copied
  and stays an npm workspace member. The host serves and publishes none of a module's UI package files, whether the
  module is referenced as a package or as a project. When the host generates its schema, the export checks each
  copy's `rpc-schema.json` against its module's export, apart from the prefix, and fails the build naming the first
  difference, writing no schema; the tool's option is `--check-ui-package <folder>`. `dotnet new elarion-module --ui`
  declares the SDK and the item, and its README says how to pack. Publishing the UI package to npm as well stays
  possible and is not needed. See
  [Packaged UI modules](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/packaged-ui-modules#in-the-modules-nuget-package).
- **The application places modules' contributions** (`@swimmesberger/elarion-contributions`, ADR-0216, spec 0063).
  `createContributionRegistry` and `createContributionRegistryStore` take `placements`, built with
  `place(point, { "<contribution id>": placement })`: a placement replaces a contribution's `order`, sets any field of
  the point's payload (a navigation item's `section`, `label`, `icon`) and, with `hidden: true`, leaves it out for every
  caller, so an application moves, regroups or hides a packaged module's navigation item without editing the module.
  The contribution's id and `when` stay the module's. A placement is typed against the point, so a field the payload
  does not have does not compile. Resolution throws when a placement names an id no module contributes to its point,
  listing the point's ids and counting contributions the caller does not see, and when two placements name one id on
  one point. Without `placements` the registry resolves as before. See
  [Frontend modules](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules#place-modules-contributions).
- **MCP tools and agents under Native AOT** (`Elarion.JsonRpc`, `Elarion.Schema`, `Elarion.AspNetCore.Mcp`, the agent
  packages, ADR-0208). A tool's input schema is built from the request's JSON metadata
  (`RpcMcpInputSchema.Build(JsonTypeInfo, …)`), with the one schema builder `rpc-schema.json` uses, so
  `Elarion.AspNetCore.Mcp`, `Elarion.Agents` and `Elarion.Agents.Copilot` are
  AOT-compatible, and an application published with Native AOT lists the same tools as its JIT build. Under Native AOT
  only, a request described by a hand-written `JsonSerializerContext` does not have its initializers observed: a
  non-nullable member whose only default is an initializer is listed as required.
- **Agents** (`Elarion.Abstractions`, `Elarion`, `Elarion.JsonRpc`, `Elarion.AspNetCore.Mcp`, new `Elarion.Agents`,
  ADR-0207, spec 0058). An application can offer the signed-in user an agent: a model behind a model endpoint that
  calls the application's own operations as that user, through the same pipeline as every other transport, so
  authorization, validation, tenancy, idempotency and audit apply unchanged. `OperationTransports.Agent` is a new
  transport, included in `All`; an operation opts out with `Transports = OperationTransports.All & ~OperationTransports.Agent`,
  as it opts out of MCP, and an assembly built before this release offers agents nothing. `UseAgents` defines each
  agent: its instructions, the operations it may call (chosen by module, tag or name, minus exclusions; an agent that
  chooses none gets none), the tools of remote MCP servers, skill folders and a model. A query runs without asking, a
  command asks the user, a previewable command shows its preview first and commits with the preview's fingerprint, and
  a `[RequiresDecision]` error goes to the user, not the model; an unanswered approval answers `UserNotAvailable` after
  `ApprovalTimeout` (10 minutes), and the policy is replaceable (`IAgentApprovalPolicy`). The package composes the
  **Agents module**, the first module a framework package ships: `agents.sessions.create`, `.list`, `.delete`,
  `agents.models.list` and `agents.approvals.answer` on the operation wire and over connections, and the streamed turn
  `RunAgentTurn`, a stream handler the host maps over SSE (replaced by the AG-UI run endpoint, with approvals answered
  by a resume: see the AG-UI entry above). Sessions belong to their user and tenant; another user's
  session is not found. Session state goes through `IAgentSessionStore` (`Elarion.Abstractions.Agents`); the default
  keeps it under `AgentsOptions.SessionDirectory` on one node. An operation an agent runs records `agent.session_id`
  and `agent.tool_call_key` in its audit record's details (`AuditScope.SetCallDetail`). The call's key,
  `AgentCall.KeyFor`, is a bounded hash of the session and tool-call ids, and is its idempotency key
  (`RpcToolCallOptions.IdempotencyKey`): a tool-call id can be hundreds of characters long, and is kept exact
  everywhere else. `agents.models.list` leaves out a model the endpoint marks `supports_tools: false`, and a session on
  one is refused (`agents.model_without_tools`). Tool calls a model makes in one message each ask and run on their own. The MCP server leaves out an operation only agents may call.
  An agent runtime is a separate package; a host with agents and no runtime refuses to start.
- **Agent runtime** (new `Elarion.Agents.Copilot`, ADR-0207). The agent runtime over `Microsoft.Copilot.SDK` (pinned to
  2.0.12; the package follows the SDK's releases): one runtime per host, shared by every user's sessions, started on
  the first turn as a child process Elarion supervises (`UseCopilotAgentRuntime`; in-process and TCP are options). A
  lost runtime fails the open turns with `agent.runtime_lost`, and the next turn starts a new one that resumes the
  session from the agent session store, where the runtime's session state goes. The model endpoint is the runtime's
  only provider; the system prompt is Elarion's base text and the agent's instructions; only an agent with skill
  folders gets the skill tool. The runtime (about 430 MB per platform) is downloaded at build time and redistributed
  under the GitHub Copilot CLI License: the package puts its `LICENSE.md` next to it in the build and publish output.
  `ElarionAgentsSpawnedOnly=true` leaves out the in-process library (about 190 MB) when the runtime is spawned.
  The SDK needs `Microsoft.Extensions.AI.Abstractions` 11.0.1: an application that references the package and pins
  Microsoft.Extensions.AI itself pins at least that (see the package page's pinned versions).
- **Agent sessions on PostgreSQL** (`Elarion.Agents`, ADR-0207). The durable `IAgentSessionStore` on the
  SQL session: sessions and their ownership record in `elarion_agent_sessions`, the runtime's session state in
  `elarion_agent_session_files`, from a migration stream of its own (`Elarion.Agents`), so a session resumes on any node.
  A host that names a PostgreSQL database gets it in place of the file-system store. With
  more than one node, a session's turns and the answers to its approvals must reach the same node: route by session, or
  run agents on one node.
- **The people directory** (`Elarion.Abstractions`, `Elarion`, `Elarion.Identity`, `Elarion.Testing`,
  ADR-0204, spec 0053). A packaged module knew people only by id: Elarion answered a principal's roles and claims, not
  its name or its groups, so every module that shows people declared a required port of its own for them, and one that
  asked for groups one person at a time asked once per row. `IPeopleDirectory` (`Elarion.Abstractions.Identity`)
  answers, for many string ids in one call and in the scope's tenant, the display names of people
  (`FindPeopleAsync`) and groups (`FindGroupsAsync`) and the groups of each person (`GroupsOfAsync`); an unknown id is
  absent, and `FindPersonAsync`, `FindGroupAsync` and `GroupsOfAsync(string)` are single-id extensions. It is a
  **shared port**: a `[RequiredPort]` declared in an assembly that belongs to no module is now required by every module
  that injects it through a constructor, so a host that composes such a module and registers no directory refuses to
  start, `Module Budgets requires IPeopleDirectory, and no implementation is registered.`, and the composition
  document lists it under the module. Elarion registers none by default.
  `AddElarionPostgreSqlIdentityPeopleDirectory(name?)` registers one over the Identity tables on the SQL session
  (users are people, named by user name or an expression; roles are groups), and `InMemoryPeopleDirectory` is one a
  module's tests fill by hand.
- **The application's public base URL** (`Elarion.Abstractions`, `Elarion`, `Elarion.AspNetCore`, ADR-0205, spec 0054).
  A module knew its own path but not the address clients reach the application at, so one that shows a client's base
  URL, puts a link in a mail or registers an OAuth redirect URI or a webhook read it from the current request: wrong
  behind a proxy without forwarded headers, missing in a scheduled job, and, for a link sent to someone else, whatever
  `Host` the caller wrote. A host now states it once as the configuration value `PublicBaseUrl` (such as
  `https://example.com/suite`), and a module asks the scoped seam `IPublicBaseUrl` (`Elarion.Abstractions.Hosting`):
  `ToAbsoluteUrl("/ai-gateway/v1")` gives the absolute URL of an application-relative path, `GetRequired()` the base URL
  and `Find()` the base URL or `null`. Unset, building a URL fails with a sentence naming `PublicBaseUrl`, except in a
  request in the Development environment, which supplies the request's scheme, host and path base. A malformed value
  refuses the start. An application with a domain per tenant registers its own `IPublicBaseUrl`.
- **Protected columns** (`Elarion.Abstractions`, `Elarion.DataProtection`, `Elarion.EntityFrameworkCore`, `Elarion.Sql`,
  ADR-0206, spec 0056). A module that kept a secret per row (an upstream's API key, a refresh token) stored it as
  plaintext or wrote its own encryption. A property of type `ProtectedValue` is now a protected column on both tiers:
  the generated `ConfigureElarion` of a `[GenerateDbSets]` context maps it to text with no configuration
  (`ProtectedValueConverter` for an entity configured by hand), and the SQL generator maps and binds it like a
  converted type (`ELSQL013` refuses it as a key). The application protects and unprotects through `IColumnProtector`
  with a purpose that names the column and the row; the new `Elarion.DataProtection` package implements it over the
  Data Protection key ring secret settings use, under a purpose of its own, and answers whether a value under a retired
  or revoked key needs writing again. A host composed with `AddElarion` refuses to start when a composed module's type
  injects `IColumnProtector` and none is registered (`ElarionCapability.ProtectedColumns`), and, outside Development,
  when the key ring is not persisted, or is persisted anywhere but the file system without `ProtectKeysWith…`
  (ADR-0227): Data Protection writes its keys in the clear otherwise, and a key ring in the database would rest beside
  the columns it protects.
- **A packaged module's HTTP routes are tested in its reference host, and what a host must give it is listed before
  start** (`Elarion.Testing.AspNetCore`, `Elarion`, `Elarion.Templates`, spec 0055). The module template's reference
  host had no HTTP, so a module's `[HttpEndpoint]` and `MapEndpoints` routes went untested; and an `[Auditable]`
  handler made an audit trail a host requirement that only the start check named. The new package's
  `ElarionWebTestFixture` serves a host the test composes on a `WebApplicationBuilder` in memory, with every Elarion
  route mapped; `CreateClient(user)` calls it as that user, whatever authentication the host has, and makes the next
  test scope start from a reset. `ElarionHostRequirements.Of(services, module)` lists a module's required ports and the
  providers of the capabilities its handlers use, from the registrations before a provider is built; the start check
  now refuses from the same list, with the same sentences. The composition document lists each module's
  `"capabilities"` and whether the host provides them. A module created with `dotnet new elarion-module` gets the web
  fixture as its reference host (its test project references `Elarion.Testing.AspNetCore` in place of
  `Microsoft.Extensions.Hosting`), an install test over HTTP, and a requirements test that writes the list into its
  README between `<!-- elarion:host-requirements -->` markers. A module made from an earlier template keeps working;
  to adopt the change, take the template's `ReferenceHost.cs`, `RequirementsTests.cs` and README block.
- **A module's EF Core context takes its provider from the host** (`Elarion.EntityFrameworkCore`,
  ADR-0203, spec 0052). A packaged module registered its context with
  `AddElarionDbContext<T>((options, connection) => options.UseNpgsql(connection))`, so it chose the database's EF Core
  provider, referenced its package, and could not be composed by a host on SQLite. The host now names the provider
  once, after its database, with `UseDbContextProvider((options, connection) => options.UseNpgsql(connection))`
  (`AddElarionDbContextProvider` on a service collection), and a module registers its context with
  `AddElarionDbContext<T>()`, or `AddElarionDbContext<T>(options => options.UseSnakeCaseNamingConvention())` for
  options that do not depend on the database; `UseDbContext<T>()` does the same for the application's own context.
  On SQLite such a context names a table in a schema `{schema}_{name}`, as a module's SQLite scripts do (ADR-0143). A
  host that composes such a context without a provider refuses to start, naming the context. Registrations with a
  provider delegate are unchanged: the host's provider is not applied to them.
- **A packaged module's settings come with the module** (`Elarion`, `Elarion.Abstractions`, `Elarion.Settings`,
  `Elarion.Generators`, spec 0057). A module's `[SettingDefinitions]` container reached the host's catalog only when it
  was `public`, which `ELMOD011` forbids in a module's implementation assembly, and only when the host named it. The
  module's generated services now register its containers, `internal` ones included, as one `ModuleSettingDefinitions`
  (hook `AddSettingDefinitions`), gated with the module, and the catalog takes them. A host that composes a module
  declaring settings without `AddElarionSettings` refuses to start with a sentence naming the module, where it failed
  in dependency-injection validation before, and `ElarionHostRequirements` lists the settings subsystem among such a
  module's host requirements (kind `Settings`), so a packaged module's README block names it.
- **`ISettingsManager.ApplyAsync` saves a form of settings** (`Elarion.Settings`, spec 0057). It takes `SettingChanges`
  (`Set`, `Reset`), skips a pinned setting the form leaves at its pinned value, refuses the whole form when it would
  change or reset a pinned one (one `settings.pinned` failure naming the keys and their environment variables, data
  `SettingChangesFailure`), and otherwise writes every change in order (`SettingChangesApplied`). Admin pages no longer
  need their own "write unless pinned" helpers.
- **The module template's UI package generates its client** (`Elarion.Templates`, `Elarion.Schema`, ADR-0202, spec
  0051). A module created with `dotnet new elarion-module --ui` wrote its module name and permissions by hand and had
  no client: a module's reference host is a test project, which the schema tool cannot run. Its test project now has a
  schema test that builds the reference host without starting it, exports the module's schema and compares it with
  `web/rpc-schema.json`, writing a missing file and rewriting one that differs (the test then fails once). The UI
  package's `build` and `typecheck` run `gen:rpc` first, and its manifest binds `createContributionKit<ModuleVocabulary>()`.
  `OperationSchemaExporter.Generate(IServiceProvider, OperationSchemaExportOptions?)` exports from a built host's
  services, reading the vocabulary as the schema tool does; the tool now calls it.
- **A module's client carries its capability vocabulary** (`@swimmesberger/elarion-client-generator`, ADR-0200, spec
  0049). The client generated from a module schema (`--module`) had no vocabulary: the generator writes it only into
  `session-client.ts`, for a schema with `elarion.session`, so a packaged UI module declared its module name and
  permissions by hand, and a removed operation left a `when` clause that compiled and hid its item. The generator now
  writes `vocabulary.ts` for a module schema: `Modules`, `Permissions`, `Flags` and `Roles` with `ModuleName`,
  `PermissionName`, `FlagName` and `RoleName` (an axis the module names nothing on is `never`), and `ModuleVocabulary`
  for `createContributionKit<ModuleVocabulary>()`. Rename it with `--vocabulary <file>`. A host schema's output is
  unchanged.
- **A packaged UI module's navigation follows where the application mounts it** (`@swimmesberger/elarion-contributions`,
  `@swimmesberger/elarion-ui-headless`, ADR-0201, spec 0050). A module's manifest named its default path, so an
  application that passed another path or parent to the route factory (`timeTracking(rootRoute, "hours")`) got a
  navigation item that led nowhere, with no error. A contribution may now write a path relative to its module's routes,
  `to: "~/"` or `"~/entries"`; `defineExtensionPoint(id, { paths: ["to"] })` declares which payload fields are paths
  (`shellNavigation` and `shellQuickActions` declare `to`); a route factory marks its top route with
  `staticData: { elarion: { module: "<name>" } }`, typed by the `/tanstack-router` entry; `moduleMounts(router)` reads
  each module's mount from the created router; and `createContributionRegistry` and `createContributionRegistryStore`
  take `{ mounts }` and resolve every module-relative path against its module's mount. A module-relative path of a
  module that is not mounted fails the registry with a sentence naming the module and the fix, and a module mounted
  twice fails `moduleMounts`; a path that starts with `~` without being module-relative (`"~entries"`) fails too.
  `resolveModulePath(path, mount)` does the same join for a search provider that builds links into its module's pages.
  Applications and modules with absolute paths are unchanged; to adopt it, mark the
  route factory's top route, write `to: "~/"`, and pass `{ mounts: moduleMounts(router) }` where the registry is built.
  `dotnet new elarion-module --ui` marks the top route of the module it creates.
- **A declared query answers what its statement returns: a single value, a plain row type, or nothing**
  (`Elarion.Sql`, ADR-0197, spec 0047). A `[SqlQuery]` method answered only rows of a `[SqlRecord]` or `int`, the
  rows changed, so a count, a sum or an id from `RETURNING` fell back to an interpolated `QueryValueAsync<T>`, and a
  response type was copied out of a record written for the purpose. The generator now reads the statement's main verb:
  a statement that returns rows (`SELECT`, `VALUES`, `TABLE`, `WITH … SELECT`, or a change with `RETURNING`) answers
  `List<T>`, `T` (exactly one row; none or several throw) or `T?` (one or `null`), where `T` is a `[SqlRecord]`, a
  single value (`long`, `bool`, an enum, a typed id; read exactly as `QueryValueAsync<T>` reads it, NULL `null` only
  for a nullable answer) or a plain row type (any class, record or struct, built through its constructor and settable
  properties, each member read from the column of its name or its snake_case); a statement that changes rows answers
  `int`; and any statement may answer `SqlQuery` without a type argument, run for its effect. With a schema
  snapshot the build checks the answer against the result columns: `ELSQL075` (a single value over other than one
  column), `ELSQL076` (a type that cannot be read as a plain row type), `ELSQL077` (a column no member reads), and
  `ELSQL038`–`ELSQL040` for each value. An enum or converted type that only a declared query reads or binds is now
  registered with the assembly too.
- **Optional filters of a declared query fold into query variants** (`Elarion.Sql`, ADR-0194, spec 0044). A search
  written `WHERE (@author IS NULL OR author = @author)` ran as one text: SQLite scanned the table on every call, and
  PostgreSQL, once a few calls left the filter out, kept a plan that scanned it for calls that set it too. The
  generator now writes one text per combination of the filtered parameters being null or not, each filter replaced by
  `(TRUE)` or by its condition, and the one the values choose runs; each variant is planned with its index and
  checked against the snapshot. The fold is exact under SQL's three-valued logic, and only the exact shape is folded.
  New diagnostics: `ELSQL072` (filters over more than five parameters, run as one text), `ELSQL073` (a null test that
  is not an optional filter). `[SqlQuery(sql, FoldOptionalFilters = false)]` keeps one text.
- **Declared queries: plain SQL on a `static partial` method** (`Elarion.Sql`, ADR-0194, spec 0043). A statement
  whose text never changes was still composed on every call, its placeholders numbered and its values boxed through
  the interpolation handler. `[SqlQuery("… WHERE customer_id = @customerId …")]` on a `static partial` method in the
  handler answers a `SqlQuery<T>`, which `db.RunAsync(query, ct)` runs, and the generator writes the body: the text in both forms as constants (as written, and with `$n` for
  PostgreSQL, numbered by first appearance), each parameter bound as a column of its type binds, a `null` typed, the
  rows read by the record's mapper, in the session's transaction. A declared query is a described statement, checked
  against the schema snapshot like any fixed text. New diagnostics: `ELSQL069` (a
  placeholder without a parameter or a parameter without a placeholder), `ELSQL070` (a method the generator cannot
  write), `ELSQL071` (`$n` placeholders or two statements).
- **Combobox, date, duration and sheet components** (`@swimmesberger/elarion-ui`, `@swimmesberger/elarion-ui-headless`,
  spec 0045). `ComboboxField` picks one record by searching a list method as the person types (the params member
  `search` names), or by filtering fixed `options`; it says when more match than it shows. `DateField` shows and reads a
  calendar date in the shell's locale and sends ISO text, with a calendar whose weeks start on the locale's first day
  and which the keyboard drives. `DurationField` reads `1:30`, `1.5`, `1,5`, `1.5h`, `90m` and `1h 30m`, shows `h:mm`,
  and sends whole minutes or `TimeSpan` text by the member's type in the request schema. Text a field cannot read keeps
  the form from sending. `Sheet` is the edge panel the pickers open in below the `sm` breakpoint. The headless package
  gains `parseDuration`, `formatDuration`, `parseLocalDate`, `weekStart`, `calendarMonth`, `useListSearch`, and on the
  form `setIssue` and `schema`. No new runtime dependency. See
  [Pickers](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages#pickers).
- **`db status` compares every EF Core model with the schema snapshot** (`Elarion.Sql`,
  `Elarion.EntityFrameworkCore`, ADR-0192, spec 0023, FR-026). An application that moves from EF Core to the
  SQL tier one table at a time had two descriptions of the tables not yet moved, the scripts with their snapshot and the
  EF model, and nothing compared them. The drift check now compares each registered context's design-time model with
  the snapshot, for every table both describe: a column one side lacks or spells otherwise (on PostgreSQL a name that
  differs only in case, since EF Core quotes every name), the type by the catalog's name without modifiers, the
  nullability, the primary key, and a unique key the model declares that the database lacks. `db status` prints each as
  `model` and exits with 1; `db snapshot` prints them against the snapshot it wrote without failing; a table only one
  side knows is a `note`. In a test: `EntityFrameworkSchemaDrift.Compare(context, snapshot)`. New seam:
  `IModelSchemaDescriber`, registered by `AddEntityFrameworkCreateScripts()` (called by the package defaults); new API
  `SchemaDrift.CompareModel`. See
  [An EF Core model and the snapshot](https://elarion.wimmesberger.dev/docs/capabilities/migrations#an-ef-core-model-and-the-snapshot).
- **A request member the schema requires but the server does not is a build warning** (`Elarion`, ADR-0184). A settable,
  non-nullable value-type member of a handler's request (`bool StartRaising { get; set; }`) without an initializer,
  `required`, `[JsonRequired]` or `[Required]` is required in `rpc-schema.json`, while the serializer binds its default
  when a caller leaves it out. It is now `ELRPC023` (warning) for handlers on the operation wire or MCP; a constructor
  parameter is not reported. Give the member an initializer or make it nullable to make it optional, or mark it
  `required` so a call without it is refused. See
  [Diagnostics](https://elarion.wimmesberger.dev/docs/reference/diagnostics#elrpc--operation-generation).
- **From `EnsureCreated` to a migration stream** (`Elarion.Sql`, `Elarion.EntityFrameworkCore`,
  ADR-0188). An EF Core application whose schema came from `Database.EnsureCreated()` had no way onto the migration
  plan but a throwaway program. `dotnet run -- migration add create_schema --from-dbcontext AppDbContext` now writes
  the context's create script (what `Database.GenerateCreateScript()` writes) as `Migrations/V{timestamp}__create_schema.sql`
  of the application's stream, or of a module's with `--stream`, without opening a connection; it refuses to write it
  twice or onto a stream that has versioned steps, where `--kind B` writes it as a baseline script instead.
  `dotnet run -- db baseline <version> [--stream <name>]` marks a database whose tables exist as being at that version
  (`BaselineAsync`), so the script never runs there. The option needs `Elarion.EntityFrameworkCore`, which
  registers the generator through `builder.AddElarion(…)` (or `services.AddEntityFrameworkCreateScripts()`); the seam is
  the new `IModelScriptGenerator` of `Elarion.Sql`. The Billing sample now creates its schema from such a script
  instead of a hosted `EnsureCreated`. See
  [From EnsureCreated to a migration stream](https://elarion.wimmesberger.dev/docs/capabilities/migrations#from-ensurecreated-to-a-migration-stream).
- **A declared property of a record shaped by the snapshot maps by its own name** (`Elarion.Sql`, ADR-0185). In a
  `FromSchema` or `FromStatement` record, a property without `[SqlColumn]` maps to the column of its name, else the
  one that differs only in case, else its snake_case name, so `public required string UserId` reads `"UserId"` and
  `CreatedAt` reads `created_at`. A property that matches several columns alike is the new error `ELSQL065`; name its
  column with `[SqlColumn]`. See
  [Records from the schema](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#records-from-the-schema).
- **`UseModuleRoles()` names the modules it leaves to the application role** (`Elarion.Sql.PostgreSql`). A
  module that declares no schema gets no role, and a host whose modules all own no schema got only the application's
  role, with nothing in the log but `Handed N object(s) of schema public to the database role {prefix}$app`. `db migrate`
  now logs once, at `Information`, how many modules own no schema and which, and that their tables stay with the
  application role, so no module boundary applies to them. See
  [Migrations › Module roles](https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-roles).
- **A route parameter the request does not receive is a build warning** (`Elarion`). A `POST`/`PUT`/`PATCH`
  `[HttpEndpoint("pages/{slug}")]` binds its request from the JSON body only, so the `{slug}` a client sent was dropped
  without a word, as was a `GET`/`DELETE` token that no member is named like. It is now `ELHTTP008` (warning), with
  constraints, defaults, optional and catch-all tokens read as their name. Drop the token, map the handler as `GET` or
  `DELETE`, or bind the token with `[FromRoute]` beside a `[FromBody]` payload. See
  [Diagnostics](https://elarion.wimmesberger.dev/docs/reference/diagnostics#elhttp--http-endpoint-generation).
- **`SECURITY DEFINER` in a module's migration script is a build warning** (`Elarion`, ADR-0181). Such a routine runs
  with the module role's rights for every caller, and every role may execute it by default, so it reads past the module
  boundary. The read scan of a module's migration scripts now reports it as `ELMOD029` (warning), case-insensitive,
  outside comments and string literals; it stays a warning under `TreatWarningsAsErrors` and is suppressed the normal way
  when the door is intended. See
  [Diagnostics](https://elarion.wimmesberger.dev/docs/reference/diagnostics#elmod--module-boundaries).
- **JSON metadata of types many modules share is generated once** (`Elarion`, `Elarion.Abstractions`, ADR-0180). Every
  module that reached a shared-kernel type described it again in its `{ModuleClass}ElarionJsonMetadata`, though only
  one copy is used. An assembly marked `[assembly: SharedJsonMetadata]` now gets one
  `{RootNamespace}.ElarionSharedJsonMetadata` for its public types under no module that the generator can describe,
  announced with `[assembly: SharedJsonContext]`; a module of that assembly or of one that references it leaves those
  types out of its own metadata and its registration contributes the shared class, once however many modules do. A
  library with a hand-written context announces it with `[assembly: SharedJsonContext(typeof(Context))]` and needs only
  `Elarion.Abstractions`. `ELRPC016` counts a covered type as covered, so a module record that reaches a shared type
  only the shared assembly can describe (a private setter `[JsonInclude]` includes) builds; `ELRPC030` (error) refuses
  an announced context no module can contribute. Five modules reaching ten shared types went from 100 described types
  and 359,220 generated characters to 28 and 116,378. See
  [Shared-kernel types](https://elarion.wimmesberger.dev/docs/capabilities/serialization#shared-kernel-types).
- **A read of a schema no module of the application owns does not build** (`Elarion`, `Elarion.Abstractions`,
  ADR-0171). A packaged module that references nothing of a module it reads records the read without an owner, so a
  host that composed it without that module built, and the statement failed at run time. The host's build now reports
  a composed module that names a relation in a schema no module it composes or references owns as `ELMOD027` (error),
  unless the schema is `public` or a system schema, the read is in the code of an `[OptionalSource]` handler one of
  whose sources is not composed, or the schema is declared with the new `[assembly: ExternalSchema("cron", …)]` on the
  host or on the module that relies on it: an extension's schema, or the application's own when it is not `public`.
  The read scan also stops reading a `FROM` inside a function call's parentheses (`EXTRACT(year FROM t.at)`) and a C#
  string that does not start like SQL text (prose such as `"Loaded from settings.json"`). See
  [Reading across modules](https://elarion.wimmesberger.dev/docs/concepts/modules#reading-across-modules).
- **The module read scan sees names without a schema, `COPY` and triggers** (`Elarion`, `Elarion.Sql`, ADR-0182). A
  statement that names `payments` instead of `billing.payments` read another module's private table unreported. A
  project with a PostgreSQL schema snapshot now resolves such a name as the application's connection would: along a
  `SET search_path` earlier in the same text, else in the application's schema (the snapshot's `defaultSchema`), else
  in the one schema of the snapshot that holds a relation of that name; a read or write it resolves to another
  module's relation is `ELMOD020` or `ELMOD021` like a qualified one. Where several schemas hold it, one of them
  another module's, `ELMOD030` (warning) asks for the schema. `COPY name FROM` is a write and `COPY name TO` a read,
  `CREATE`, `DROP` and `ALTER TRIGGER … ON name` a write, and a function body written as a string literal is scanned
  like a dollar-quoted one. A name the code completes at run time (`$"… FROM billing.{table}"`, `"… FROM billing." +
  table`, `{0}`, `%I`) is no longer read as the part the text holds; `ELMOD035` warns about it (see above).
  See [Reading across modules](https://elarion.wimmesberger.dev/docs/concepts/modules#reading-across-modules).
- **A view column's nullability follows subqueries and unions** (`Elarion.Sql.PostgreSql`, ADR-0183). `db snapshot`
  follows a view's plan below its root: a subquery in `FROM`, or a grouped view another view joins, by the column names
  the view's rewrite rule gives it; a `UNION` or `UNION ALL` column is non-null when it is in every branch and nullable
  when it can be NULL in one; a literal on an outer join's nullable side is nullable. `INTERSECT` and `EXCEPT` never
  call a column nullable, and `GROUPING SETS`, a custom scan, a CTE and a subquery of a described statement stay
  unknown. Run `db snapshot` again: a non-null property over a column now proven nullable fails the build
  (`ELSQL024`, `ELSQL040`), and a record from the schema gets non-null properties for the columns now proven
  non-null. See [Views](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#views).
- **A view column's nullability is derived from the view's plan** (`Elarion.Sql.PostgreSql`, `Elarion.Sql`,
  `Elarion.Sql.Generators`, ADR-0178). `db snapshot` plans each view and materialized view with `EXPLAIN (VERBOSE,
  FORMAT JSON)` and records a column as non-null only when the plan proves it: a `NOT NULL` column of a base table or
  view outside the nullable side of an outer join, a literal, `count(*)`, a ranking function, or a `coalesce` with a
  non-null argument. A column it cannot prove is recorded without `nullable`, as unknown. A module read surface read
  with a non-nullable property for a column that can be NULL now reports `ELSQL024` (a `[SqlRecord(Schema, Table)]` over
  the view) and `ELSQL040` (a described statement); a `FromSchema` record over a view, and a row record from a
  statement over one, get non-nullable properties where the plan proves them. A statement column read from a view is
  decided by the statement's own plan. The snapshot's format is now 2: this version reads formats 1 and 2, an older
  Elarion refuses format 2. Run `db snapshot` again to record it. See [Views](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#views).
- **Row records from a statement** (`Elarion.Sql`, ADR-0176): `[SqlRecord(FromStatement = nameof(Query))]` names a
  static member of the record that returns `new SqlStatement($"…")` of fixed text. The build registers the statement
  for `db snapshot`, and the generator writes one property per result column from its description: named from the
  column, typed by it, and nullable unless the description says it cannot be NULL, so a column of the outer side of an
  outer join is nullable. A declared property replaces the generated one and is checked against its column.
  `ELSQL063` refuses an invalid `FromStatement` or a column it cannot map or name; `ELSQL064` warns while the snapshot
  does not describe the statement and stays a warning under `TreatWarningsAsErrors`.
- **The outer side of an outer join is nullable in the schema snapshot** (`Elarion.Sql.PostgreSql`, ADR-0176, spec
  0040). `db snapshot` plans each described statement with `EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)` and records a
  column read from the nullable side of a left, right or full join as nullable, so `ELSQL040` reports a non-nullable
  property for it. Run `db snapshot` again to record it.
- **Many rows by key in one statement** (`Elarion.Sql`, ADR-0175, spec 0040). A keyed `[SqlRecord]` gets
  `DeleteManyAsync(keys)` and `UpdateManyAsync(keys, Order.Set.X(v))` over the rows-by-keys predicate, and
  `OverwriteManyAsync(rows)` or, when versioned, `UpdateManyAsync(rows)`: one `UPDATE … FROM unnest(…)` on PostgreSQL,
  a row at a time on SQLite and for records with an array column. The versioned write is all or none and answers
  `concurrency.conflict` with `StaleRowsData { Changed, Missing }` (new in `Elarion.Abstractions`), the positions of the
  stale rows; inside a unit of work it runs behind a savepoint. A key given twice is refused. See
  [Many rows by key](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#many-rows-by-key).
- **`CopyInAsync(rows)`: binary COPY on the SQL session** (`Elarion.Sql`, ADR-0174, spec 0040). Writes a record's
  rows with PostgreSQL's binary `COPY … FROM STDIN` in one statement, inside the session's transaction, through a writer
  the generator emits under `[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]`: no reflection, NativeAOT-safe,
  every column that is not `[SqlGenerated]` with its provider conversion and its column's type (the parameter's, else
  the schema snapshot's). On SQLite, or for a record without the Npgsql provider, it inserts as `InsertManyAsync` does.
  Measured at parity with a hand-written `NpgsqlBinaryImporter`, about 150 times faster than `InsertManyAsync` at
  10,000 rows. See [Copy many rows](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#copy-many-rows).
- **Unique constraints as declared errors** (`Elarion.Sql`, ADR-0173, spec 0040). `[SqlUnique("ux_clients_email",
  typeof(ClientEmailTaken))]` maps a unique constraint or index of a record's table to a `[DeclaredError]` type, built
  from the row by property name. `InsertAsync`, `UpsertAsync`, `UpdateAsync(row)`, `OverwriteAsync(row)` and
  `InsertOrGetAsync(row)` of such a record answer `Result<T, TError…>` instead of throwing on the violation; on
  PostgreSQL inside a transaction the statement runs behind a savepoint sent in the same round trip, so the unit of work
  goes on. An unmapped violation still throws. The schema snapshot records each table's unique constraints and indexes
  by name (`uniqueConstraints`), checked by `ELSQL060` to `ELSQL062`; run `db snapshot` to write them. See
  [Unique constraints as declared errors](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#unique-constraints-as-declared-errors).
- **`InsertOrGetAsync(row)`** (`Elarion.Sql`, ADR-0173). A keyed record whose key is not generated inserts the row
  unless one with its key exists, and answers `SqlInsertOrGet<T>(Row, Inserted)` with the row as stored.
- **Module roles in PostgreSQL** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  `Elarion.EntityFrameworkCore`, `Elarion.Testing`, ADR-0172, ADR-0248, spec 0089).
  `UsePostgreSql(…).UseModuleRoles()` (or after `UseTenantStores`) gives every module with a schema a
  `NOLOGIN` role, `{login}_{schema}`, that owns its schema's objects and may only use the other modules' schemas and
  read their read surfaces, and the application a role, `{login}$app`, for its own stream and the framework's stores;
  `PostgreSqlModuleRoleOptions.RolePrefix` replaces the login in the names. `db migrate` creates the roles, grants the
  login membership in each `WITH INHERIT TRUE, SET TRUE` (PostgreSQL 16 and later), hands each module's objects to its
  role, runs each stream under its role, so a migration script that reads another module's private table is refused
  (SQLSTATE 42501), then hands the role what the login created in the module's schema while the stream ran (a code step
  on a connection of its own), and grants each read surface and revokes the rest, on every run; a login without
  `CREATEROLE` stops it with a message that says so. `db drop-stream` drops the module's role with its schema, after
  each role that granted it a right on a table takes the right back. While it serves, a host of several modules sends
  no role statement and costs the database what a host without module roles costs: it runs as the login, which
  inherits every role, so the database refuses nothing between its modules, and the build's checks on the SQL text are
  the boundary there. A host that runs as one module is refused the rest:
  `UseModuleRoles(roles => roles.RunAs = "Statistics")` names a module as `[AppModule]` declares it, and every
  connection of the application's database and of each tenant's store starts with that module's role (the start-up
  option `-c role=…`, after the `Options` the application set), and keeps it after it went back to the pool. The
  database then refuses a statement on another module's private relation with SQLSTATE `42501`, whatever the login may
  do, a superuser included; the module's own tables, the read surfaces and the framework's stores stay open to it. It
  is for a module's own test host, the reference host of a packaged module, or a process that serves one module.
  `db migrate` and `db drop-stream` connect as the login, on a connection of their own, so they work on a database
  that has no roles yet; run `db migrate` before such a host serves. The services of a database command do not serve,
  so they do not run as the module: `db migrate`, `db seed`, `db reset` and the others connect as the login throughout,
  a code step, required data and a seed that resolve a session of their own included. Where the host's own services
  migrate (a migration at start, the test fixture, a store per tenant migrated while the host serves), such a step
  runs under the module's role; one that uses its step's context runs as the login. The host refuses to start when `RunAs` names no composed module, or one without a schema, and when the
  application handed `AddElarionPostgreSql` a data source of its own: the role is set on a data source the framework
  builds. `ElarionTestDatabase.ResetAsync`, and with it `ElarionTestFixture`, empties the tables over the test
  database's own connection string, and `TenantStoreTestFixture` each tenant's store over the store's own, so a fixture
  over such a host migrates and resets. Calling `UseModuleRoles()` on a SQLite host throws. The module template's
  reference host, and the Billing sample's packaged module's, run as their module. See
  [Module roles](https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-roles). New API:
  `PostgreSqlModuleRoleOptions` (`RolePrefix`, `RunAs`), the `ISqlSessionEnlistment` members `PrepareStatement[Async]`
  and `ReleaseConnection`, the `IMigrationSession` hooks `BeginPlanAsync`, `EnterStreamAsync`, `CompleteStreamAsync`
  and `EndPlanAsync` with `MigrationSessionPlan`, and an optional `PostgreSqlModuleRoleOptions` on the
  `PostgreSqlMigrationDatabase` constructors.
- **Read surfaces and derived read dependencies** (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`,
  ADR-0171). A module publishes the relations of its schema other modules may read with `[ReadSurface("schema.name", …)]`
  on its `[AppModule]` class or `[assembly: ReadSurface]` in its contract assembly; every other relation of its schema
  is private. The build finds the schema-qualified names a module's SQL text names (string literals, `[SqlRecord]`
  tables, `.sql` files) and makes a module that reads another module's relation depend on it: the read dependency
  orders the modules and their migration streams, and is never one of the switches, since a switched-off module keeps
  its tables. `MigrationStream.ReadSurface` carries the published relations; `ElarionComposedModule` gains `Reads`,
  `OptionalReads` and `ReadSurface`, and the composition document `reads`, `optionalReads` and `readSurface`. Reads
  are recorded in each assembly's manifest (`Elarion.Manifest.Reads.v1`, `Elarion.Manifest.ReadSurface.v1`,
  `Elarion.Manifest.OptionalSource.v1`), so the host checks what a module's own build could not. See
  [Reading across modules](https://elarion.wimmesberger.dev/docs/concepts/modules#reading-across-modules).
- **Diagnostics for cross-module reads** (`Elarion`, ADR-0171): `ELMOD020` (a read of a private relation), `ELMOD021`
  (a write of another module's relation), `ELMOD022` (a migration script naming an optional source), `ELMOD023` (an
  invalid read surface), `ELMOD024` (a read of a module the application does not compose), `ELMOD025` (a private read
  only the host could check) and `ELMOD026` (an invalid `[OptionalSource]`), all errors. `ELMOD009` now names read
  cycles too. See [Diagnostics](https://elarion.wimmesberger.dev/docs/reference/diagnostics).
- **The drift check does not switch off for a read of another module's read surface** (`Elarion.Sql`, ADR-0171). A
  record or a fixed-text statement over a relation another module publishes is checked against the schema snapshot
  like any other, so a change of the view breaks its reader's build (`ELSQL021`–`ELSQL023`, `ELSQL037`–`ELSQL039`).
  Where the check would switch off it is now an error: `ELSQL043` for such a statement that a current or unreadable
  snapshot does not describe (any other stays the warning `ELSQL041`), `ELSQL044` for such a record without a readable
  snapshot, or a record from the schema without any (any other stays `ELSQL028` or `ELSQL030`). A stale snapshot
  stays the warning `ELSQL027`. A project without a snapshot that reads another module's surface gets the warning
  `ELSQL045` once. The build `db snapshot` runs on sets the new MSBuild property `ElarionSqlSnapshotBuild=true`
  (`dotnet run -p:ElarionSqlSnapshotBuild=true -- db snapshot`), which turns the two errors back into the warnings.
  The nullability of a view's columns is still not checked: PostgreSQL keeps no NOT NULL for them.
- **Optional sources** (`Elarion.Abstractions`, `Elarion`, ADR-0171). `[OptionalSource("Module")]` on a handler makes
  its reads of that module an optional dependency: the generated pipeline gets `OptionalSourceGateDecorator`, which
  answers the not-found a closed feature answers while the application does not compose the module (it fails closed
  without a composition description), at the feature gate's place inside authorization. A composed module that
  configuration switches off still counts as composed: its tables stay, so the handler keeps reading them.
- **The TimeTracking sample reads across modules** (ADR-0171, ADR-0172). A new `Statistics` module, in a project of
  its own, reports in SQL over TimeTracking's read surface `time_tracking.booked_hours` (a required source, with a view
  of its own over it) and joins Payroll's `payroll.hourly_rates` in an `[OptionalSource("Payroll")]` handler, without
  referencing Payroll. Payroll gains the `payroll` schema with a rates table and `payroll.setRate`; the host turns on
  `UseModuleRoles()`, a test of Statistics runs on a host that runs as Statistics and is refused TimeTracking's private
  table, and the module projects check their statements against the host's schema snapshot. See
  `samples/TimeTracking/README.md`.
- **Orphaned migration streams are reported, and `db drop-stream` drops one** (`Elarion.Sql`,
  `Elarion.Sql.PostgreSql`, `Elarion.Sql.Sqlite`). A history table that no stream of the plan
  keeps its history in, left by a module the application no longer composes, is listed by `db status` and
  `db migrate` as `orphaned` without failing either; its schema and data stay, so a module composed again resumes
  from its recorded history. `db drop-stream <schema> [--force]` drops it deliberately: the schema with its tables,
  data and history on PostgreSQL (`DROP SCHEMA … CASCADE`), the history table alone on SQLite. It refuses a stream of
  the plan, switched off or not, a schema without history, and outside Development a call without `--force`; on a
  store per tenant it takes `--store`, `--all-stores` and `--own-store`. New API: `MigrationValidationResult.Orphaned`,
  `IMigrationRunner.FindOrphanedStreamsAsync` and `DropStreamAsync`, and `IMigrationSession.FindHistoriesAsync` and
  `DropStreamAsync` for a provider, each a default interface member. See
  [When the composition changes](https://elarion.wimmesberger.dev/docs/capabilities/migrations#when-the-composition-changes).
- **A test fixture for a store per tenant** (`Elarion.Testing`, `Elarion.Testing.PostgreSql`, ADR-0166, spec
  0037). `TenantStoreTestFixture` leases the tenant catalog per parallel test worker, provisions the tenants it
  declares, and keeps their stores beside the catalog: a database `{catalog}_{tenant}` on the PostgreSQL test server,
  files in the new `ElarionTestDatabase.TenantDirectory` on SQLite, dropped with the catalog. `BeginScopeAsync(tenantId,
  user)` rolls back inside one tenant and `RunInScopeAsync(tenantId, …)` commits. A reset drops and forgets the tenants
  a test provisioned, activates a declared tenant a test suspended, and empties each declared tenant's store and writes
  its required data again. See
  [A store per tenant](https://elarion.wimmesberger.dev/docs/capabilities/testing#a-store-per-tenant).
- **Database commands per tenant** (`Elarion.Sql`, ADR-0166, spec 0037). On a store per
  tenant, `db migrate`, `db status`, `db seed` and `db reset` take `--store <id>`, `--all-stores` or `--own-store`.
  Without one, `db migrate` and `db status` act on the catalog and then every active tenant's store, each under a
  heading; `db seed` runs on scopes without a tenant; `db reset` drops every tenant store the catalog records, then
  the catalog. `db reset --store` rebuilds one tenant's store and `db reset --own-store` is refused. A tenant migrated
  on its own is recorded in the catalog. **Breaking** for code written against an earlier build of
  `Elarion.Sql`: `ITenantStoreMigrator` gains `ListTenantsAsync`, `OpenAsync` (a `TenantStoreTarget`) and
  `DropStoresAsync`, and `ITenantStoreProvider` gains `CreateTools`. `db status` on a store per tenant now checks every
  active tenant's store as well as the catalog. See
  [Commands on a store per tenant](https://elarion.wimmesberger.dev/docs/reference/commands#on-a-store-per-tenant).
- **The in-memory integration bus carries the publisher's tenant** (`Elarion`, ADR-0166, spec
  0037). An integration event published in a scope inside a tenant is delivered to consumers in a scope inside the same
  tenant, as the outbox delivers, so under a store per tenant a consumer reads and writes the tenant's store; before,
  it ran without a tenant and was refused there. See
  [In-memory integration bus](https://elarion.wimmesberger.dev/docs/capabilities/events/backends#in-memory-integration-bus).
- **Settings change notifications from a tenant store** (`Elarion.Settings`, ADR-0166, spec 0037). A setting written in a
  tenant's store is told on the catalog once the write's unit of work commits, so the matching watches fire on
  every node; a rolled-back write is never told. Before, no node heard it. See
  [Settings changes across nodes](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores#settings-changes-across-nodes).
- **Declared errors as the cases of the result** (`Elarion.Abstractions`, `Elarion`, ADR-0170, spec 0038). A handler
  names its own errors in its return type: `Result<T, TError1>` up to `Result<T, TError1, …, TError6>` is a C# union of
  the value, each declared error and `AppError`, and each declared error is a type marked
  `[DeclaredError(code, kind, Message = …)]`. The handler returns a case directly; a caller in process that resolves
  `IHandler<TRequest, Result<T, TError…>>` gets the case back and its `switch` is exhaustive. The pipeline and the
  transports still see `Result<T>`: a case reaches them as an `AppError` with its code and kind and the case as `Data`.
  The operation's error contract, the schema and the generated client take the cases with the case as typed `data`.
  New diagnostics `ELRPC017` to `ELRPC022`. See
  [Results & errors](https://elarion.wimmesberger.dev/docs/concepts/results-and-errors#declared-errors-the-cases-of-the-result).
- **The generated client's call error is an open union** (`@swimmesberger/elarion-client-generator`, ADR-0170). Every
  `RpcError` carries `declared`, whether the called method declares its code; `rpcCallError(method, error)` gives a
  caught error as `RpcCallError<M>`, the method's declared errors (`declared: true`) or `RpcUndeclaredError`
  (`declared: false`), so a switch over the declared codes is checked and an unknown code is never one of them.
- **Packaged UI modules discovered from the dependencies** (`@swimmesberger/elarion-contributions`, ADR-0165, spec
  0036). `elarionUiModules()` from the new `/vite` entry is a Vite plugin: every dependency or development dependency
  whose `package.json` carries `"elarion": { "module": "<name>" }` is listed by `virtual:elarion-ui-modules`
  (`uiModules`, with each package's `manifest` and `routes`; types in `/vite-client`), and each package becomes one of
  Tailwind's sources in the stylesheet that imports Tailwind, so its classes are compiled without an edit. A malformed
  marker or two packages of one module fail the build. `PackagedUiModule` describes an entry; a packaged module's
  manifest joins the application's in one registry. See
  [Packaged UI modules](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/packaged-ui-modules).
- **The route factory convention** (`@swimmesberger/elarion-contributions/tanstack-router`, ADR-0165). A packaged UI
  module exports `routes(parent, path?)`, generic in the parent and the path, and the application mounts its pages
  with one line, `rootRoute.addChildren([..., ...timeTracking(rootRoute)])`, keeping their ids, paths and params
  typed. `RouteFactory` names the shape. Inside, the module links relative to its own routes; links to other modules
  go through the shell contract's navigation.
- **The module template's UI package is discoverable** (`Elarion.Templates`, ADR-0165). `dotnet new elarion-module
  --ui` now writes the marker into `web/package.json` and a route factory with a first page into `web/src/routes.tsx`;
  the package adds `@tanstack/react-router` and `react` as peers.
- **The composition document** (`Elarion`, ADR-0163, spec 0035). `dotnet run -- composition` (or `./MyApp
  composition` on the published application) writes `elarion-composition.json` to the content root, or with
  `--output <file>|-` elsewhere: what the host composes, for the tool that deploys it. The modules in initialization
  order with their implementation, contract and part assemblies and versions, dependencies, switch and whether it is
  on, schema, required ports and the types that implement them, extension points and their contributions,
  permissions, roles and flags, and the host's scheduled jobs. The command reads the registrations without building a
  provider or opening a database, and the bootstrapper describes what the build knows through the new
  `ElarionComposition.Describe`; nothing to add to a host that already calls `RunElarionCommandAsync`. See
  [The composition document](https://elarion.wimmesberger.dev/docs/capabilities/hosting#the-composition-document).
- **The module template: `Elarion.Templates`** (ADR-0163, spec 0035). `dotnet new install Elarion.Templates`, then
  `dotnet new elarion-module --name Contoso.TimeTracking [--ui] [--elarion-version <version>]` creates a packaged
  module: a contract assembly with a required port and an extension point, the implementation with a schema and a
  migration stream of its own, a test project that is the module's reference host with the install test (a fresh
  PostgreSQL in a container) and the missing-port test, and with `--ui` a UI package on the contribution kit. See
  [A packaged module from the template](https://elarion.wimmesberger.dev/docs/concepts/modules#a-packaged-module-from-the-template).
- **`ELMOD018`** (`Elarion`, ADR-0163): an assembly of a module that references an implementation assembly of another
  module (one that declares it, or one of its parts) is a warning, once per reference, at the module declaration;
  reference the other module's contract assembly instead. The host is exempt. A module that references another's
  implementation today fails a build with `TreatWarningsAsErrors`.
- **Commands of a package on the application command line** (`Elarion.Abstractions`, ADR-0163): a package registers an
  `IElarionCommand` (the groups it answers to, and `RunAsync` with an `ElarionCommandContext`), and
  `RunElarionCommandAsync` runs it.
- **The operation wire** (`Elarion.AspNetCore`, ADR-0161, spec 0034). Each operation is served at its own URL,
  `POST /rpc/invoices.create` with the request DTO as a JSON body, and a query (`IQuery`) under `QUERY` (RFC 10008)
  as well. The answer is `200` with the response, `204` for an operation without a value, or a problem details body
  with `code`, `data` and `reference` and the status `[HttpEndpoint]` routes give the error's kind; a request without a
  JSON content type is `415`, an unknown operation `404`, a body that does not bind `400`. The `Idempotency-Key` header
  keys an `[Idempotent]` call. `app.MapElarionOperations(prefix = "/rpc")` maps one named endpoint per operation and
  returns their route group; `MapElarion()` maps them at `/rpc` unless the host did. See
  [Operation wire](https://elarion.wimmesberger.dev/docs/capabilities/transports/operations).
- **OpenAPI describes the operation wire** (`Elarion.AspNetCore.OpenApi`, ADR-0161): each operation is a path item
  with its name as `operationId` and its module as tag; under OpenAPI 3.2 a query is described under `query` and
  `post`, under 3.0 and 3.1 under `post`.
- **The schema names the prefix and each operation's module, and exports one module** (`Elarion.JsonRpc`, the export
  tool, ADR-0161, ADR-0162). `rpc-schema.json` gains `prefix`, the path the host mapped its operations at, and a
  `module` on each method. `--module <name>` (`JsonRpcSchemaExportOptions.Module`) writes the schema of one module:
  its operations, capability module, feature flags, permissions, roles and constants; the client generated from it
  is the module's own client and exports `rpcModule`.
- **`ELMOD019`** (ADR-0162): two modules that declare one operation name (compared without case) are a build error;
  rename the operation in one of them. A duplicate inside one module stays the warning `ELRPC003`.
- **The composition document lists each module's operations** (`Elarion`, ADR-0162): `operations`, the names of the
  module's operations on the operation wire, sorted, in format 1.
- **Described statements on the SQL tier** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  ADR-0159, spec 0032). On PostgreSQL, `db snapshot` now describes every fixed-text statement of the application on its
  throwaway database, without running it, and writes the parameter and result column types into
  `elarion-sql-schema.json` (a new optional `statements` list, format 1 unchanged). The build then fails on a statement
  the database refuses (`ELSQL037`) and on a record read from a result that does not fit it (`ELSQL038` a missing
  column, `ELSQL039` a type, `ELSQL040` nullability); a statement the snapshot does not describe is the warning
  `ELSQL041`, and `db status` fails on it. A statement composed at run time (`SqlWhere`, `SqlOrderBy`, a fragment in a
  variable) is not described. Run `db snapshot` once more after upgrading; the first run of a project without a
  snapshot describes its statements on the second. See
  [Described statements](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#described-statements).
- **Column tokens and `SqlOrderBy`** (`Elarion.Sql`, ADR-0159, spec 0032). Every `[SqlRecord]` gains `SqlColumns`,
  one `SqlColumn<TRecord>` per mapped column (`Order.SqlColumns.CreatedAt`, `.Qualified` for `orders.created_at`),
  which splices into a statement as the column's name. `SqlOrderBy.Ascending(token)`, `Descending`, `By` and
  `ThenAscending`, `ThenDescending`, `ThenBy` build an immutable order of tokens only that splices as
  `ORDER BY a ASC, b DESC`, beside `SqlWhere`. See
  [Sorting by a column a request names](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#sorting-by-a-column-a-request-names).
- **`ELSQL042`** (`Elarion.Sql`, ADR-0159): text that is not a compile-time constant passed to
  `SqlStatement.Verbatim` or to a hand-made `SqlColumn<TRecord>` is a warning; a justified
  `[SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "…")]` allows it in its scope. Existing calls that
  splice a variable report it, and fail a build with `TreatWarningsAsErrors`: sort with `SqlOrderBy`, or suppress
  with the reason the text is trusted.
- **Described pages, and null orders and the reverse on `SqlOrderBy`** (`Elarion.Sql`, ADR-0168, specs 0031 and
  0032). The statement a fixed-text `QueryOffsetPageAsync`, `QueryKeysetPageAsync` or `QueryCountAsync` call takes is
  now a described statement: `db snapshot` records the derived-table read the call runs
  (`SELECT * FROM (…) AS elarion_page`, `SELECT count(*) FROM (…) AS elarion_count`), and the build checks a page
  against the record it reads (`ELSQL037`–`ELSQL041`), the record named or inferred from the `SqlSortMap<T>`. An
  application on PostgreSQL that pages lists runs `db snapshot` again, or its paging calls warn with `ELSQL041`.
  `SqlOrderBy`'s methods take a `SqlNullOrder` (`Default`, `First`, `Last`), which renders `NULLS FIRST` or
  `NULLS LAST` and orders NULLs alike on PostgreSQL and SQLite; `Reversed()` gives the exact reverse of an order, and
  `SqlOrderTerm` carries `Nulls` and `Reversed()`. A nullable column still cannot be a `SqlSortMap` key. See
  [Sorting by a column a request names](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#sorting-by-a-column-a-request-names).
- **A store per tenant on the SQL tier** (`Elarion.Tenancy`, ADR-0160, spec 0033). Each tenant's data lives in a
  database (PostgreSQL) or a file (SQLite) of its own inside one instance: register
  `AddElarionTenantStores(PostgreSqlTenantStores.On(catalogConnectionString))` or
  `AddElarionTenantStores(SqliteTenantStores.In(catalogConnectionString, directory))` instead of `AddElarionPostgreSql`/`AddElarionSqlite`.
  The configured database is the tenant catalog (`ITenantCatalog`: tenants, their state, their store, the tenants a
  login may enter); `ITenantStores` provisions a tenant as one operation that resumes after a failure, and suspends,
  activates, exports (`pg_dump`, `VACUUM INTO`) and erases one; the host's migration plan runs the catalog's steps and
  then the tenant's on every active tenant's store, a few at a time, and records where each stands. The scope's
  `ISqlSession` is its tenant's store and refuses a scope without a tenant, and a tenant that is
  unknown, not active or behind the node's plan (`TenantStoreUnavailableException`); `ITenantLoop` runs work in every
  active tenant with bounded concurrency and one result each. Pools per tenant are small, opened on first use and
  closed when idle. See
  [A store per tenant](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores).
- **A store per tenant in the composition entry** (`Elarion.Tenancy`, ADR-0152,
  ADR-0160): `builder.AddElarion(e => e.UseTenantStores(PostgreSqlTenantStores.On(catalogConnectionString)))` and
  `e.UseTenantStores(SqliteTenantStores.In(catalogConnectionString, directory))` name the tenant catalog as the host's database, so a
  host with a store per tenant composes with `AddElarion` instead of being refused as naming no database.
  `ElarionDatabase.IsOwnStore` tells a package default that the database is the application's own store. The package defaults put
  the outbox, idempotency keys and the audit trail on the tenant's store; the handler cache's
  PostgreSQL second level is not registered under a store per tenant, so no tenant's cached results land in the
  catalog. A `null` connection string still builds the host for the schema export; the start refuses a missing
  catalog connection string, a missing SQLite directory and a missing migration plan (`AddElarionMigrations`). See
  [Register it](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores#1-register-it).
- **The framework's background work under a store per tenant** (`Elarion.Abstractions`, `Elarion.Sql`,
  `Elarion.Messaging.Outbox`, `Elarion.Sql.PostgreSql`, `Elarion.Auditing`, `Elarion.Blobs`,
  `Elarion.Settings.DataProtection`, ADR-0164, spec 0033). The outbox's delivery and retention purge, the idempotency
  keys' purge, the audit retention, the blob and staged-upload garbage collectors and the settings' start-time
  re-protection now run in every tenant store the node serves, four at a time
  (`TenantStoreOptions.BackgroundConcurrency`), in scopes inside the tenant: the outbox delivers each tenant's messages
  and its consumers write to that tenant's store. Before, each was refused without a tenant, and the outbox logged
  "Outbox delivery cycle failed" on every poll. A tenant whose work fails is logged with its id and the others go on.
  The workers reach the stores through the new loop across stores, `IStoreLoop`, which `Elarion.Sql` registers;
  a host with one database registers none and its workers run as before. `TenantRunResult` moves to
  `Elarion.Abstractions.MultiTenancy`. See
  [The framework's own background work](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores#the-frameworks-own-background-work).
- **The session on the application's own store** (`Elarion.Sql`, ADR-0160): `ISqlOwnStoreSession` and `ISqlOwnStoreDatabase`, the session and
  handle on the database that belongs to no tenant, a type of their own beside `ISqlSession`. On a host with one
  database that session is the scope's session; `AddElarionSqlOwnStoreDatabase(factory)` keeps it apart.
- **Two sets of migration steps** (`Elarion.Sql`, ADR-0160): `MigrationStream.Store` puts a stream in the
  application's own set (`MigrationStore.Own`) or every tenant's (`Every`, the default); `MigrationRunnerFactory` builds a runner of one
  set over any database, `MigrationPosition` says where a store stands, and `MigrationStreamInfo.Store` reports the set.
- **Pagination on the SQL session** (`Elarion.Sql`, ADR-0158, spec 0031). `db.QueryOffsetPageAsync<T>(sql, request,
  sort, maxSize, ct)` and `db.QueryKeysetPageAsync<T>(sql, request, sort, requestedSort, maxSize, ct)` page the
  statement a handler writes without paging: the session reads it as a derived table, orders it by the request's
  sort, seeks past a cursor (a row-value comparison when every key runs one way), limits it and counts it
  (`QueryCountAsync`). The pages are the EF tier's `OffsetPage<T>` and `Page<T>`, read from `IOffsetPageRequest` and
  `IKeysetPageRequest` with the same size clamp, so the schema, the TypeScript client and `useList` work unchanged. A
  `SqlSortMap<T>` maps sort keys to the record's sortable columns, which the generator now writes as
  `Record.SortBy.Column` for every non-nullable column of a type a cursor carries; it shares `Validate`, the sort
  grammar and the schema export (`sortKeys`, `maxSortLevels`, `ELRPC012`) with `SortMap<T>`. See
  [Pages](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#pages).
- **`SortKeySet` and `PageSize`** (`Elarion.Sql`): the sort grammar, the cap and `Validate` shared by `SortMap<T>`
  and `SqlSortMap<T>`, and the page-size rule (`DefaultMax` 100, `Fallback` 20) of both tiers.
- **Test support for applications on the SQL session: `Elarion.Testing` and `Elarion.Testing.PostgreSql`**
  (ADR-0154, spec 0027). Subclass `ElarionTestFixture` once per application and start the real host in
  `StartHostAsync` with the database it hands you; it leases a migrated database per parallel test worker from a pool
  (a PostgreSQL container through `PostgreSqlTestServer`, any image, or a named server; SQLite files through
  `SqliteTestServer`), and refuses a host that connects elsewhere. `BeginScopeAsync(user)` opens a test scope whose
  transaction rolls back what the handlers committed, and `scope.SendAsync` runs a command through the full pipeline;
  `ResetAsync` empties the tables and writes the required data again for a test whose code commits, and the next
  scope after such a test resets first. `Statements.Repeated()` lists a statement run many times on one session, a
  query per row. Without a container runtime the fixture records `UnavailableReason` and the tests skip. See
  [Testing](https://elarion.wimmesberger.dev/docs/capabilities/testing).
- **Required data as a step of the migration plan, and seed data** (`Elarion.Sql`, ADR-0154, spec 0027). An
  `IRequiredData` (`AddRequiredData<T>()`) is a repeatable step of kind `data` that runs under the plan's lock after
  the versioned steps and again when its `Revision` changes, beside repeatable scripts. An `ISeedData`
  (`AddSeedData<T>()`) holds development data: `dotnet run -- db seed` loads it into a migrated database, and
  `db reset --seed` rebuilds the development database with it; both run in Development only unless `--force`.
  `IMigrationRunner.RunRepeatableStepsAsync` runs every repeatable step again. See
  [Required data](https://elarion.wimmesberger.dev/docs/capabilities/migrations#required-data).
- **`IMigrationDatabaseTools.EmptyTablesAsync`** (`Elarion.Sql.PostgreSql`, `Elarion.Sql.Sqlite`): empties every
  table but the plan's histories and the kept tables, restarting identities; what a test reset uses.
- **`SqlCommandListeners`** (`Elarion.Sql`): an `ISqlCommandListener` is told about every command the SQL tier
  creates; one field read while none listens.
- **Exclusive commands** (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`, ADR-0156, spec 0029).
  `[Exclusive(scope, keyMembers…)]` on a command handler makes commands that name the same scope and carry the same
  key values run one after another: `[Exclusive("settlement", nameof(Command.SettlementId))]`, or
  `[Exclusive("invoices.numbering")]` for one constant key. A new exclusive stage takes the transaction-scoped advisory
  locks on `scope:key` (the key scheme of `AdvisoryLockAsync`) as the first statement of the command's unit of work,
  inside the transaction or idempotency stage, every key once in one stable order; on SQLite the write transaction
  holds them, and the in-memory unit of work keeps a lock per key. The wait ends with the lock timeout and answers
  `concurrency.locked`; on an `[Idempotent]` command a declared `LockTimeout` bounds that wait, so `ELTX003` is not
  reported for one. The generator writes the key function, so nothing is read at run time; `ELTX004`–`ELTX008`
  report misuse. `IUnitOfWork` gains `AdvisoryLockAsync(keys, lockTimeout, ct)`, whose default throws
  `NotSupportedException`. The EdgeTelemetry sample registers a device exclusively per device id, and the Billing
  sample numbers invoices exclusively. See
  [A command that names what excludes it](https://elarion.wimmesberger.dev/docs/capabilities/coordination#a-command-that-names-what-excludes-it).
- **A lock without a transaction is a build warning** (ADR-0156). A call of a lock API in the class of a query handler,
  or of a `[NoTransaction]` command handler that opens no transaction, is `ELTX009`.
- **Row and advisory locks on the SQL session** (`Elarion.Sql`, ADR-0151, spec 0024). A record with `[SqlKey]` gets a
  find by key with a `RowLockMode`, `sql.FindAsync(Order.ByKey(id), RowLockMode.NoKeyUpdate, ct)`, which reads the row
  and holds it until the session's transaction ends, and, for a record with a version,
  `FindAsync(key, expectedVersion, mode, ct)`. `AdvisoryLockAsync`, `TryAdvisoryLockAsync` and `AdvisoryLockAllAsync`
  lock keys no row holds, under the names and the key scheme of the EF Core helpers. Every lock refuses to run
  without a transaction and on a database other than PostgreSQL and SQLite. On SQLite the lock is the write
  transaction itself: the call checks for one and sends nothing, and a transaction the session began deferred
  (`ReadUncommitted`) is refused. See
  [Row and advisory locks](https://elarion.wimmesberger.dev/docs/capabilities/coordination#row-and-advisory-locks).
- **`Elarion.Testing`, with the concurrent test call** (ADR-0151, spec 0024). `ConcurrentCalls.SendAsync(services,
  command, count)` sends a command many times at once, each copy in its own dispatch scope through the full pipeline
  and released together, and returns every result in order, so "one succeeds, the others conflict" is one
  assertion; `RunAsync` does the same for any call. It refuses a host whose unit of work does not roll back. See
  [Concurrent commands](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#concurrent-commands).
- **Archive tables on the SQL tier** (`Elarion.Sql`, ADR-0155, spec 0028). `[SqlArchive]` on a keyed `[SqlRecord]`
  gives it an archive table (`orders_archive` by default: the live table's columns, `archived_at` and `archived_by`,
  no keys), and a row deleted softly moves there: `db.ArchiveAsync(Order.ByKey(id), stamp)`, with a version
  `db.ArchiveAsync(order, stamp)` (a `Result`, `concurrency.conflict` or not found), `db.RestoreAsync(key)` and
  `db.FindArchivedAsync(key)` (the newest first, as the generated `OrderArchived` record with its mapper). Child rows
  move with `db.ArchiveWhereAsync<T>($"…", stamp)` and `RestoreWhereAsync<T>`, with the handler's predicate; nothing
  cascades. `SqlArchiveStamp.Of(timeProvider, currentUser)` gives the time and the caller. `RetentionDays` generates
  `OrderArchived.PurgeExpiredAsync(db, now)` for a scheduled job. On PostgreSQL a move is one statement; on SQLite a
  copy and a delete in one transaction. Queries of the live table need no predicate. See
  [Archive tables](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#archive-tables).
- **`ELSQL031`–`ELSQL034`** (`Elarion.Sql`, Error): a misplaced `[SqlArchive]` (no key, a column named like the
  stamp, its own table, a negative retention), and, with a current schema snapshot, an archive table the snapshot
  lacks, one that does not match its live table, and a live column the record does not map, which archiving would
  lose.
- **Rows and children by keys on the SQL tier** (`Elarion.Sql`, ADR-0157, spec 0030). Every keyed `[SqlRecord]` gets
  `db.FindManyAsync(Order.ByKeys(ids), ct)`, one statement that returns the rows of a set of keys in key order
  (`ByKeys` for a key of one column; a composite key builds its keys with `ByKey`), and
  `db.FindManyAsync(keys, RowLockMode.NoKeyUpdate, ct)`, which locks them in key order, so the SQL session locks
  several rows as `LockRowsAsync` does on a context. `[SqlForeignKey(typeof(Order))]` on a child's property declares
  the column that holds its parent's key; the generator writes `OrderLine.ForeignKeys.Order`, and
  `db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders, ct)` loads the children of a set of parents in one
  statement and returns them grouped (`children.Of(order)`); `Group(rows)` groups rows of a hand-written statement.
  On PostgreSQL the statement binds one array per key column, so its text is the same for every number of keys; on
  SQLite the keys expand into an `IN` list. No navigation property, no lazy loading. See
  [Related rows](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#related-rows).
- **`ELSQL035`–`ELSQL036`** (`Elarion.Sql`, Error): a `[SqlForeignKey]` that cannot be resolved (a parent that is not
  a keyed record of the project, a property whose type or storage differs from the parent's key, a count of
  properties that does not match it, a JSON, array or unmapped property, an invalid name), and, with a current schema
  snapshot, a foreign-key column whose type differs from the parent's key column. `ByKeys` and `ForeignKeys` are
  reserved member names of every `[SqlRecord]` (`ELSQL011`).
- **Required ports and extension points** (`Elarion.Abstractions`, ADR-0153, spec 0026). A module marks a public
  interface `[RequiredPort]` when it needs exactly one implementation from the host or another module, and
  `[ExtensionPoint]` when it consumes any number of contributions as `IEnumerable<T>`. The host refuses to start while a
  composed module that is switched on has a required port with no implementation (`Module TimeTracking requires
  IWorkerDirectory, and no implementation is registered.`) or with several, naming them; an extension point with no
  contribution is no gap. A port belongs to the module of the assembly or namespace that declares it, is gated with
  its module's switch, and is found at build time, from each assembly's manifest and from the symbols of a referenced
  contract assembly. `ELMOD016` (Error) reports a port that belongs to no module, `ELMOD017` (Error) one that is not
  public. See
  [Cross-module communication](https://elarion.wimmesberger.dev/docs/concepts/cross-module-communication#required-ports-and-extension-points).
- **Build properties `ElarionGeneration` and `ElarionBootstrapper`** (`Elarion`, ADR-0152, spec 0025):
  `ElarionGeneration=false` turns generation off for an assembly that references the package for its types only;
  `ElarionBootstrapper=true|false` overrides which assembly gets the bootstrapper. See
  [Configuration › Build properties](https://elarion.wimmesberger.dev/docs/reference/configuration#build-properties).
- **UI packages: `@swimmesberger/elarion-ui-headless` and `@swimmesberger/elarion-ui`** (npm, ADR-0112, ADR-0148,
  spec 0021). The headless package binds a generated client once (`defineElarionClient`) and holds the state of
  lists (offset, keyset or no paging; the method's sort keys, levels, presets and size limits), commands (decisions,
  previews, server field errors, invalidation of the lists a command touches) and forms (client validation against
  the request schema, required marks from nullability), with React hooks on TanStack Query (`useList`,
  `useCommand`, `useCommandForm`, `useCanCall`) and the shell contract a module runs in (`ShellProvider`,
  `useShell`, navigation, capabilities, notifications, confirmation, labels and formatting, transport, error
  boundary, and the extension points `shellNavigation`, `shellSettingsSections`, `shellDashboardWidgets`,
  `shellSearchProviders`, `shellQuickActions`); `/tanstack-router` adapts a TanStack router. The styled package
  ships `theme.css` with shadcn/ui's token names and neutral light and dark values, primitives with shadcn/ui's
  APIs on Radix, and the bound components: `DataTable`, `CommandForm` and its fields, `ConfirmDialog`,
  `DecisionDialog`, `PreviewDialog`, `ErrorState`. The application sets the token values and keeps its shell
  layout. The Billing sample's web app runs on them and no longer carries copied shadcn/ui components. See
  [UI packages](https://elarion.wimmesberger.dev/docs/concepts/frontend-modules/ui-packages).
- **Database commands in the application** (`Elarion.Sql`, ADR-0150, spec 0023). A host that calls
  `if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;` before `Build()` answers
  `dotnet run -- db migrate`, `db status` (exit code 1 when a step is pending or invalid, the schema snapshot is
  stale, or the database differs from it), `db snapshot`, `db dump` (a baseline script of one stream, through
  `pg_dump` on PostgreSQL), `db reset` (Development only unless `--force`) and `migration add <name>` (an empty
  `V{UTC timestamp}__{name}.sql`). A command builds its own service provider from the builder's registrations and
  starts no hosted service. `AddElarionPostgreSql` and `AddElarionSqlite` register the provider's
  `IMigrationDatabaseTools`; `IMigrationRunner.DescribePlan()` lists the streams and steps of the plan. See
  [Commands](https://elarion.wimmesberger.dev/docs/reference/commands).
- **The schema snapshot, `elarion-sql-schema.json`** (`Elarion.Sql`, ADR-0150, spec 0023). `db snapshot`
  runs the whole plan, code steps, EF Core steps and every stream included, on a throwaway database and writes every
  table and view with its columns, keys, comments and allowed values, PostgreSQL enum types, and the steps it was
  written from, sorted, for review. `SchemaDrift.CheckAsync(services, snapshot)` compares a live database with it.
  See [The schema snapshot](https://elarion.wimmesberger.dev/docs/capabilities/migrations#the-schema-snapshot).
- **The drift check and records from the schema** (`Elarion.Sql`, ADR-0150, spec 0023). With a snapshot in the
  project, the generator checks every `[SqlRecord]` against its table at build time: columns, types (by a
  compatibility table on PostgreSQL, by affinity on SQLite), nullability, the key (the primary key or a unique key)
  and the names of enums stored by name against the column's `CHECK` values or enum labels. A partial record with
  `[SqlRecord("t", FromSchema = true)]` gets an `init` property per column it does not declare (`Omit` leaves
  columns out), with the key, generated columns and version taken from the table. `Elarion.Sql` ships a
  `buildTransitive` file that hands the snapshot (`ElarionSqlSchemaSnapshot`) and the embedded migration scripts to
  the generator. See
  [The schema snapshot in the build](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#the-schema-snapshot-in-the-build).
- **`ELSQL021`–`ELSQL030`** (`Elarion.Sql`): a table, column, type, nullability, key or enum names that do not match
  the snapshot (`ELSQL021`–`ELSQL026`, Error), a snapshot older than the scripts (`ELSQL027`, Warning) or unreadable
  (`ELSQL028`, Warning), a column a record from the schema cannot generate (`ELSQL029`, Error), and a record from the
  schema waiting for its snapshot (`ELSQL030`, Warning). The warnings stay warnings under `TreatWarningsAsErrors`.
- **Mapped types on the SQL tier** (`Elarion.Sql`, ADR-0144, spec 0017). A `[SqlRecord]` maps strongly typed ids
  and value objects of one value through a converter, `ISqlConverter<TValue, TProvider>` with static `ToProvider` and
  `FromProvider`, declared on the property (`[SqlConverter(typeof(…))]`), once for the assembly
  (`[assembly: SqlConverter(typeof(…))]`) or by the type itself; flattens a value object of several values into one
  column per member with `[SqlEmbedded]` (`Money` as `total_amount`, `total_currency`; a null value object as nulls);
  stores enums by name or number (`[SqlEnum]` on an enum or a property, `UseElarionSql.EnumStorage` for the
  assembly); and, under the Npgsql provider, maps arrays (`T[]`, `List<T>`, `IReadOnlyList<T>` of a column type, an
  enum or a converted type), `IPAddress`, `IPNetwork`, `PhysicalAddress`, `NpgsqlRange<T>`, and a PostgreSQL data
  type such as `citext` or an enum type through `[SqlColumn(TypeName = …)]`. Every type works as a key where it is one
  column, in `Set` and in the whole-row update. A hand-written statement binds enums, converted values and
  `DateTimeOffset`s as the generated code does, alone, in an `IN` list and in `SqlArray.Of`, through conversions each
  assembly registers when it loads; an enum nothing registered is refused when the statement is built. All of it is
  generated code, without reflection. See
  [Mapped types](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#mapped-types).
- **`ELSQL016`–`ELSQL020`** (`Elarion.Sql`, Error): an invalid converter, a PostgreSQL-only column without the Npgsql
  provider, an invalid `[SqlEnum]`, a value object that cannot be flattened, and mapping attributes that exclude
  each other. `ELSQL013` also refuses an array, JSON or flattened key; `ELSQL001` an unsupported array element.
- **`AddElarionPostgreSql` enables ranges and network types** (`Elarion.Sql.PostgreSql`) on the data source it
  builds, next to arrays.
- **Key statements on the SQL tier: `[SqlKey]`, `[SqlVersion]`, `[SqlGenerated]`** (`Elarion.Sql`, ADR-0137, spec
  0010). A `[SqlRecord]` that marks its key gets `Order.ByKey(id)`, typed `Order.Set.*` assignments and generated
  extension methods on `ISqlSession`: `FindAsync`, `DeleteAsync` and a partial `UpdateAsync` by key; for a record
  with a `[SqlVersion]`, `UpdateAsync(row)`, `DeleteAsync(row)` and `FindAsync(key, expectedVersion)`, which compare
  the version and answer a stale row as `AppError.Conflict` with the new code `concurrency.conflict`
  (`ErrorCodes.ConcurrencyConflict`) and a missing one as not found; for a record without one, `OverwriteAsync` and
  `UpsertAsync`. A call the record cannot make does not build. `[SqlGenerated]` columns (identity keys, defaults,
  computed columns, PostgreSQL's `xmin`) are never sent and are read back with `RETURNING`. The statement texts are
  constants on the mapper, so the calls allocate less than the interpolated statements they replace. See
  [Rows by key](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#rows-by-key).
- **`ELSQL013`–`ELSQL015`** (`Elarion.Sql`, Error): an invalid key property, a misplaced `[SqlVersion]`, and a
  version type that can neither be incremented nor is generated. `ELSQL011` also reserves `ByKey` and `Set`.
- **`uint` columns** (`Elarion.Sql`): mapped, and bound as `xid` under `[UseElarionSql(Provider = SqlProvider.Npgsql)]`.
- **Baseline scripts: `B{version}__{description}.sql`** (`Elarion.Sql`, ADR-0139, spec 0012). A migration
  script that holds the schema after the step of its version runs only on a database whose history is empty, and
  every versioned step at or below its version is then skipped; a database with history never runs it. A new
  database no longer replays the whole history, old steps may be deleted, and an application leaves EF Core's
  migrations by a baseline script at the version of its last EF migration. The output of `pg_dump --schema-only`
  runs unchanged (the runner drops its `\restrict` lines, tolerates its `CREATE SCHEMA` and resets the session's
  settings after it). A database whose history ends below the newest baseline script, while the plan no longer
  holds the steps between, is refused by migrating and validating. `IMigrationSession` gains
  `ExecuteBaselineScriptAsync`, with a default implementation. See
  [Migrations](https://elarion.wimmesberger.dev/docs/capabilities/migrations#starting-a-new-database-from-a-baseline-script).
- **Concurrency failures have a default answer** (`Elarion.Abstractions`, `Elarion`, ADR-0138, spec 0011). A command
  that loses to a concurrent one gets a `Conflict` with a fixed message and the code `concurrency.conflict` (a stale
  row: reload first), `concurrency.contended` (a serialization failure or a deadlock: send it again) or
  `concurrency.locked` (a lock not available: send it again a little later), from `TransactionDecorator`, the
  `[Idempotent]` decorator and the preview decorator alike, at the begin, in the handler or at the commit. The constants are
  `ErrorCodes.ConcurrencyConflict`, `ConcurrencyContended` and `ConcurrencyLocked`, and the generator adds the three
  codes to the declared errors of every command in a framework-owned unit of work. The database's code wins over the
  exception's type. `IConcurrencyFailureClassifier` and `ConcurrencyFailureKind` let a provider name its own codes;
  `UnitOfWorkFailureContext.ConcurrencyFailure` tells a translator the kind, and a translator still answers first.
  Each failure counts on `elarion.handler.concurrency_failures` (tagged `elarion.concurrency.kind`), and a default
  answer is logged as a warning. See
  [Concurrency failures](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#concurrency-failures).
- **SQLite and EF Core classify their concurrency failures**: `AddElarionSqlite` answers a busy or locked SQLite
  database as `concurrency.locked`, on the SQL tier and for an EF Core context on SQLite, and `AddElarionDbContext`
  classifies `DbUpdateConcurrencyException` as a stale row.
- **One unit of work per request scope: the SQL session** (`Elarion.Sql`, `Elarion.EntityFrameworkCore`,
  ADR-0142, spec 0015). Registering the database (`AddElarionPostgreSql`, `AddElarionSqlite`,
  `AddElarionSqlDatabase`) registers the scoped session as `ISqlSession`, as the `IUnitOfWork` and as the new
  `ISqlSessionEnlistment`. `AddElarionDbContext<TContext>((options, connection) => …)` registers an EF Core context on
  the session's connection that enlists in its transaction: a handler on a context, a handler on the session and the
  framework stores commit and roll back together, several contexts share one database and one transaction, the
  session saves every enlisted context before it commits, and the contexts' transaction interceptors (in-memory
  integration events, settings notifications, the audit trail) observe the session's commit, rollback and savepoints.
  `ISqlSessionParticipant` is the seam for anything else that buffers writes. See
  [Persistence and transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#registering-the-session).
- **`ConfigureElarion` applies the framework's tables** (`Elarion.EntityFrameworkCore`): the method `[GenerateDbSets]`
  generates applies the entity configurations and the tables of every `[GenerateElarion{Feature}]` attribute on the
  context, so `OnModelCreating` is one call.
- **A `[DecoratorList]` decorator may take an optional service**: a reference-type constructor parameter with a
  `null` default is resolved with `GetService`, so the decorator works when nothing registers it.
- **Permission grants on `AddElarionAuthorization`** (`Elarion.Abstractions`, `Elarion`, ADR-0141, spec 0014).
  `AddElarionAuthorization(grants => grants.GrantAll("admin"))` gives a role every permission; `Grant(role, …)`,
  `GrantAllToAuthenticated()`, `GrantToAuthenticated(…)` and `GrantFromClaims(claimType)` cover the other postures.
  The default `IPermissionChecker` answers *authenticated, and granted or carrying the permission claim*. A host with
  no grant and no permission checker of its own logs a warning at start. See
  [Granting permissions](https://elarion.wimmesberger.dev/docs/concepts/authorization#granting-permissions).
- **`[RequireAuthenticated]`** (`Elarion.Abstractions`): any signed-in caller, in place of the operation's own
  permission.
- **`Queries` and `Commands` permission groups**: `ElarionPermissions.Queries`/`.Commands`, the same two on each
  resource's accessor class (`ElarionPermissions.Invoices.Commands`), on `IPermissionCatalog` and on
  `PermissionCatalogModule`. The manifest carries each permission's kind to the catalogs of other assemblies.
- **`IAuditScope.SetResourceId(id)`**: the id of the resource acted on, under the default resource type.
- **A module can span assemblies** (`Elarion.Abstractions`, ADR-0140, spec 0013). `[assembly: ModuleContracts("Name")]`
  makes an assembly that references only `Elarion.Abstractions` the module's contract assembly: its types belong to
  the module and are what other modules inject. `[assembly: ModulePart("Name")]` makes an assembly more of the
  module whatever its namespace: its services, handlers and jobs register through a generated
  `{RootNamespace}.{Module}ModulePartElarionModuleServices`, which the host calls inside the module's switch, after
  the module's own registrations and before its `ConfigureServices`. The host adds references and nothing else.
  `ELMOD011` reports a public type in an implementation assembly or a part once the module has a contract assembly;
  `ELMOD013` a part of a module the host does not compose; `ELMOD015` an assembly with more than one module role.
  The `samples/TimeTracking` sample shows one module in three assemblies and a module that depends on it. See
  [Modules](https://elarion.wimmesberger.dev/docs/concepts/modules#a-module-in-several-assemblies).
- **Module dependencies are derived from injected types** (ADR-0140). A module depends on every module a type of it,
  or of one of its parts, injects a type of through a constructor; the manifest records it, the bootstrapper orders
  the modules by it (ties by name; cycles together, `ELMOD009`), and a dependency on a module the application does
  not compose fails the build (`ELMOD012`).
- **The host refuses to start an inconsistent module composition** (`Elarion`, `ModuleSwitches.EnsureStartable`).
  `AddElarion` first fails, naming every module involved, when configuration switches off a module the host did not
  name switchable, or a module an enabled module depends on.
- **Migration streams: a module that owns a schema migrates on its own** (`Elarion.Sql`, ADR-0143, spec 0016).
  `[AppModule("TimeTracking", Schema = "time_tracking")]` gives the module a migration stream: its own version
  sequence and its own history, `time_tracking.elarion_schema_history` on PostgreSQL (the schema is created when
  missing) and `time_tracking_elarion_schema_history` on SQLite, on the application's one connection under the
  plan's one lock. The generated `AddElarion` registers the stream with the new `AddElarionMigrationStream`, outside
  the module's switch, so a switched-off module's steps still run; its scripts are found under the module's
  namespace and in its parts without an `AddScripts` call. Streams run in module dependency order, ties by name, the
  application's own steps last; every stream is checked before any step runs, and a failure leaves the streams before
  it complete. Baseline scripts, repeatable scripts, code steps, EF steps, validation and the pending list work per
  stream; `MigrationStepInfo.Stream`, `MigrationValidationError.Stream` and `MigrationFailedStateException.Stream`
  name it. `MigrationOptions.AddStream` and `MigrationStream` declare a stream by hand. Nothing changes for an
  application until a module declares its schema. See
  [Migrations](https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-migration-streams).
- **`ConfigureElarionTransactions` and `TransactionOptions`** (`Elarion`, ADR-0147, spec 0020): the host's defaults
  for every command's transaction — `LockTimeout` (five seconds; `null` leaves the database's setting), `Retries`
  (two, so three runs) and `RetryDelay` (20 ms, the ceiling of the random delay before the first repeated run).
- **`ELTX001`–`ELTX003`** (`Elarion`, generator): `[Transaction]` on a handler without a unit of work of its own
  (Error), a `LockTimeout` that cannot be read (Error), and a `LockTimeout` under idempotency, which the claim's own
  replaces (Warning).
- **`elarion.handler.transaction_retries`** (`Elarion`): a counter of the repeated runs, tagged with the handler and
  the kind of failure (`serialization_failure`, `deadlock`).
- **`IUnitOfWork.ResetAsync`, `IUnitOfWorkScope.OwnsTransaction`, `ISqlSessionParticipant.ResetAsync`**
  (`Elarion.Abstractions`, `Elarion.Sql`), with default implementations: the seams a repeated run needs. A scope says
  whether it began the transaction or joined one; only the owner runs a transaction again. `ResetAsync` discards what
  a failed run left in the scope; the EF Core participant clears the change tracker of its context.
- **Idempotency on the SQL session** (`Elarion.Sql.PostgreSql`, ADR-0145, spec 0018): the durable idempotency store with the event inbox
  (`AddElarionPostgreSqlIdempotency()`), written once against the SQL session, so it works in an EF Core host and in an
  EF-free NativeAOT host alike. See [Idempotency](https://elarion.wimmesberger.dev/docs/concepts/idempotency).
- **The framework's stores bring migration streams of their own** (ADR-0145): `Elarion.Outbox`
  (`elarion_outbox_schema_history`), `Elarion.Idempotency` (`elarion_idempotency_schema_history`) and
  `Elarion.Scheduling` (`elarion_scheduler_schema_history`), registered by the store's registration call and applied
  by the host's migration plan. Version 1 of each creates its tables only where they are missing, and refuses a
  database other than PostgreSQL with a message that names the store. See
  [Migrations](https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-migration-streams).
- **App passwords on the SQL session** (`Elarion.AppPasswords`, ADR-0145, spec 0018): the durable app-password store,
  `AddElarionPostgreSqlAppPasswords(configure)`, written once against the SQL session, so it works in an
  EF Core host and an EF-free host alike. Each call runs on a session of its own, outside the request's unit of work.
  Its table is version 1 of the stream `Elarion.AppPasswords` (`elarion_app_passwords_schema_history`). See
  [App passwords](https://elarion.wimmesberger.dev/docs/capabilities/app-passwords).
- **`Elarion.Devices.PostgreSql`** (ADR-0145, spec 0018): the durable device key and pairing-code stores,
  `AddElarionPostgreSqlDeviceIdentity(configure)`, written once against the SQL session, so they work in an EF Core
  host and an EF-free host alike. Each call runs on a session of its own, outside the request's unit of work. Their
  tables are version 1 of the stream `Elarion.Devices` (`elarion_devices_schema_history`). See
  [Device identity](https://elarion.wimmesberger.dev/docs/capabilities/devices).
- **Shares on the SQL session** (`Elarion.Sql.PostgreSql`, ADR-0145, spec 0018): the resource-grants store and the grants-backed
  `[RequireResource]` point check, `AddElarionPostgreSqlResourceGrants()`, written once against the SQL session, so
  they work in an EF Core host and an EF-free host alike. A grant joins the unit of work's transaction; the point check
  is one `EXISTS` on the request's session. The table is version 1 of the stream `Elarion.ResourceGrants`
  (`elarion_resource_grants_schema_history`). See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#sharing-with-users-and-roles).
- **Published calendars and address books on the SQL session** (`Elarion.WebDav`, ADR-0145, spec 0018): the published-collection store of CalDAV and CardDAV
  (`AddElarionPostgreSqlWebDav()`), written once against the SQL session, so a publish joins the handler's unit of
  work in an EF Core host and in an EF-free NativeAOT host alike. Its tables come from the migration stream
  `Elarion.WebDav` (`elarion_webdav_schema_history`), which creates them only where they are missing and refuses a
  database other than PostgreSQL. See
  [CalDAV](https://elarion.wimmesberger.dev/docs/capabilities/caldav#the-published-collection-store).
- **The PostgreSQL blob store and staged-upload store bring migration streams of their own** (`Elarion.Blobs.PostgreSql`,
  ADR-0145): `Elarion.Blobs` (`elarion_blobs_schema_history`) creates `stored_blobs` and `blob_contents`,
  `Elarion.Blobs.StagedUploads` (`elarion_staged_uploads_schema_history`) creates `staged_uploads`, with the names the
  EF Core mapping produced by default; version 1 of each creates the tables only where they are missing and refuses a
  database other than PostgreSQL by name. See
  [Blob storage](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#postgresql-setup).
- **Settings on the SQL session** (`Elarion.Settings`, ADR-0145, spec 0018): the durable settings store (`AddElarionSqlSettings()`), written
  once against the SQL session on PostgreSQL and SQLite, so it works in an EF Core host and in an EF-free host alike.
  Its migration stream `Elarion.Settings` (`elarion_settings_schema_history`) creates `elarion_settings` where it is
  missing. A write inside the unit of work commits with the handler's writes, and the watches hear of it with that
  commit (never on rollback, nor after a rollback to a savepoint taken before the write). See
  [Settings](https://elarion.wimmesberger.dev/docs/concepts/settings#the-database-store).
- **Web Push on the SQL session** (`Elarion.WebPush`, ADR-0145, spec 0018): the durable Web Push stores (`AddElarionSqlWebPush()`) for push
  subscriptions and the VAPID key pair, written once against the SQL session on PostgreSQL and SQLite, so they work in
  an EF Core host and in an EF-free host alike. Its migration stream `Elarion.WebPush`
  (`elarion_webpush_schema_history`) creates `elarion_push_subscriptions` and `elarion_vapid_keys` where they are
  missing. See [Web Push](https://elarion.wimmesberger.dev/docs/capabilities/web-push#wiring).
- **The audit trail on the SQL session** (`Elarion.Auditing`, new; ADR-0045, ADR-0145, spec 0018): the durable audit trail
  (`AddElarionPostgreSqlAuditing()`), written once against the SQL session, so an `[Auditable]` handler's success
  record commits with its business writes whether the handler wrote through an EF Core context enlisted in the session
  or through the session itself, and an EF-free host gets the same trail. Denial and failure records are written on a
  session of their own and survive the rollback; the opt-in retention purge moved here. Its migration stream
  `Elarion.Auditing` (`elarion_audit_schema_history`) creates `elarion_audit_log` where it is missing. See
  [Audit trail](https://elarion.wimmesberger.dev/docs/concepts/auditing).
- **`ISqlSessionEnlistment.FlushAsync`** (`Elarion.Sql`): asks every participant enlisted in the session to write what
  it holds back now, as the session does before a commit (an EF Core context saves its tracked changes). The audit
  trail calls it before it builds a record, so the changes a handler left for the commit are captured. A custom
  `ISqlSessionEnlistment` implements it.
- **`EventContextExtensions.AsTyped<TEvent>()`** (`Elarion.Abstractions`): the typed view of an `IEventContext`, the
  context itself when it is already typed. The generated event consumer registration uses it for an
  `IEventContext<TEvent>` parameter, so a transport no longer constructs a generic context type at run time.
- **Generated JSON metadata for a module's contract types** (ADR-0149, spec 0022). The module defaults generator
  writes `{ModuleClass}ElarionJsonMetadata`, a public `JsonSerializerContext` in the module's namespace, holding the
  `JsonTypeInfo` metadata of the types the framework serializes for the module (handler and stream handler contracts,
  `IIntegrationEvent` and `IClientEvent` types, `[SqlJson]` properties) and every type they reach,
  through the same `JsonMetadataServices` calls System.Text.Json's generator writes: no reflection, NativeAOT-safe.
  The module's registration contributes it after the module's contexts. Records and classes over primitives, enums,
  collections and nested records, with the common System.Text.Json attributes, need no hand-written context any
  more; a struct, a generic object type, a field or extension data still does. Every sample dropped its module
  contexts, and an event one of them published, which no context listed, no longer fails on first publish. See
  [Generated metadata](https://elarion.wimmesberger.dev/docs/capabilities/serialization#generated-metadata-for-a-modules-contract-types).

### Changed
- **Several tenants in one application: each has a store, and nothing is shared** (`Elarion.Tenancy`, every package with a table, ADR-0327)
  **[BREAKING]** for an application with tenants in it. An application without tenants has nothing to do: its tables lose a column that was always
  empty, and no page, permission or setting asks for a tenant any more. **What went:** tables that keep the rows of several tenants. The
  tenant filter of EF Core that 0.5.2 had, `[SqlTenantScoped]`, `EnforceTenantRows()` and `TenantStoreOptions.Tenant` have no replacement. An
  application that shares its tables between tenants has three ways on:

  - **Give each tenant a store**, with the package `Elarion.Tenancy` and the data on the SQL session: provision each tenant, copy its rows into its
    store with a command of yours, drop the column. See [Multi-tenancy](https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy).
  - **Keep the filter in the application**: a query filter and a `SaveChanges` interceptor of your own on the `DbContext`. Register an `IScopeStore` that
    answers `StoreScope.Of(tenantId)` as well: without it `[Cacheable]` queries serve one tenant what was read for another.
  - **Run an instance per tenant.**

  | Remove | Write instead |
  |---|---|
  | `ITenantScoped<T>`, `[GenerateElarionTenantScoping]`, `ApplyElarionTenantScoping`, `AddElarionTenantScopingEntityFrameworkCore<T>()` | one of the three ways above |
  | `[SqlTenantScoped]`, `TenantRows`, `session.TenantId<T>()`, `EnforceTenantRows()`, suppressions of `ELSQL066` to `ELSQL068` and `ELTEN001` | nothing, in a store per tenant |
  | `services.AddElarionTenantScoping(o => o.ClaimType = "workspace")` | `elarion.UseTenantStores(source, o => o.TenantClaim = "workspace")` |
  | `ITenantContext.SystemScope()`, `IsSystemScope` | `OwnStore()`, `IsOwnStore`: the application's own store. There is no scope over all tenants; use `ITenantLoop` or a job in each |
  | `elarion.UsePostgreSqlTenantStores(catalog, configure, configurePostgreSql, advisoryLockKey)` | `elarion.UseTenantStores(PostgreSqlTenantStores.On(catalog, configurePostgreSql, advisoryLockKey), configure)` |
  | `elarion.UseSqliteTenantStores(catalog, directory, configure)` | `elarion.UseTenantStores(SqliteTenantStores.In(catalog, directory), configure)` |
  | `services.AddElarionPostgreSqlTenantStores(…)`, `services.AddElarionSqliteTenantStores(…)` | `services.AddElarionTenantStores(…)` with the same source |
  | `[AcrossTenants]` | `[OwnStore]` |
  | `[PerTenant]`, `ClientEventScope.Tenant(id)`, `ClientEventScope.NoTenant` | `[PerStore]`, `ClientEventScope.InStore(StoreScope.In(services))` |
  | `ISqlCatalogDatabase`, `ISqlCatalogSession`, `MigrationStore.Catalog`, `MigrationStore.Tenant` | `ISqlOwnStoreDatabase`, `ISqlOwnStoreSession`, `MigrationStore.Own`, `MigrationStore.Every` |
  | `--tenant <id>`, `--all-tenants`, `--catalog` | `--store <id>`, `--all-stores`, `--own-store` |
  | `TenantId` on jobs, messages, journal entries, workflow runs, mails, webhooks, agent sessions, devices and client commands | nothing: enter the tenant first (`tenant.Scope(id)`). `WebhookSource.TenantId` is `Store` |
  | `ElarionPermissionSets.Jobs.AllTenants`, and those of Workflows, Mail, Webhooks and the audit trail | `TenancyPermissions.WholeApplication`, granted by name; `GrantAll` does not include it |
  | the codes `jobs.tenant_required`, `workflows.…`, `mail.…`, `webhooks.…`, `audit_trail.…`, `settings.…` | the same with `store_required` |

  **Tables.** The next `db migrate` drops the column `tenant_id` of the framework's tables. A
  table that holds rows of more than one tenant stops the migration before that table changes, and the steps that ran before it stay: move those rows into the tenants' stores or delete
  them first. In a tenant's store that a preview made, entries of a journal written before the upgrade are not found by their key, and the order of a key does
  not reach across the upgrade: let the consumers finish before you deploy.

  **Devices** of a preview were in the application's own store and are in their tenants' now. Stop the nodes, run `db migrate`, and for each tenant copy its rows
  of `elarion_devices`, `elarion_device_keys`, `elarion_device_status` and `elarion_device_history` into the same tables of its store, without `tenant_id` and without the `id` of the history. Then
  tell the index where each device is, in the application's own store: `INSERT INTO elarion_store_names (name, tenant_id) SELECT 'device:' || device_id, tenant_id
  FROM elarion_devices WHERE tenant_id IS NOT NULL`. A pairing that was open starts again.

  **SQLite.** The catalog names a tenant's file and no longer its path. All files have to be in the directory that `SqliteTenantStores.In` names.
- **`IServiceAccountStore.UpdateAsync` takes the version the account must have** (`Elarion.AppPasswords`, spec 0168) **[BREAKING]** for an
  application with a store of its own: `UpdateAsync(id, details, version, ct)`. Compare it in the step that writes unless it is null, answer
  `ServiceAccountUpdateOutcome.Changed` when it differs, and add one to `ServiceAccount.Version` with each update and each change of
  `DisabledAt`.
- **`IServiceAccounts.UpdateAsync` replaces the permissions and the refusal of app passwords as well** (`Elarion.AppPasswords`, spec
  0167). It replaces all details, so once you give accounts permissions, code that names only `Name`, `Description` and `Roles` takes them
  away and allows app passwords again. Read the account with `FindAsync` and pass on what you do not change. An
  `OnCreateServiceAccountPrincipal` of yours that builds the principal from nothing has to call the delegate that was there first, or the
  account's permissions are missing. An `IServiceAccountStore` of yours stores the new members of `ServiceAccount`, and an
  `IAppPasswordStore` of yours answers `AppPasswordStoreOutcome.Refused` for an account with `AllowsAppPasswords = false`.
- **A command waits for PostgreSQL once less** (`Elarion.Sql`). The lock timeout of a transaction goes to the server with the
  transaction's first statement instead of before it, and a transaction that sends nothing sends no timeout either. A `COPY`, a write of
  many rows and a scope whose EF Core context or own code holds the connection still set it first. **Breaking** for code that uses
  `CurrentTransaction` itself, for a command on its `Connection` or a savepoint with its `SaveAsync`: before the session has sent a statement,
  the command has no lock timeout, and a rollback to the savepoint takes the timeout away. Call `GetConnectionAsync` of the session first,
  which sets it, or make the savepoint with `IUnitOfWorkScope.CreateSavepointAsync`. Nothing else changes for an application.
- **A report of a job's progress is one statement** (`Elarion.Jobs`) instead of two: the update itself asks whether the job is still this
  run's. Nothing changes for an application.
- **An advance of a workflow run commits once less** (`Elarion.Workflows`, `Elarion.Queues`, ADR-0325). It no longer starts with a
  transaction of its own, and each step's transaction checks that the message is still this worker's. Another worker cannot take a run
  over while one of its steps is committing. `Advances` of a run counts an advance from its first write, so one whose node died before
  it wrote anything is not in it. A cancel of a job that saved its state in the command transaction no longer waits for that transaction,
  and asks the job to stop at once. For a layer of your own on the queue, `IQueueStore.LockAsync` finds the messages of a key and keeps them as they are until
  your transaction ends; an `IQueueStore` of your own needs the method. Nothing else changes for an application.
- **A sealed audit trail with nothing to seal costs one query a cycle** (`Elarion.Auditing`), and no transaction, lock or read of the last
  seal. Nothing changes for an application.
- **A command with an idempotency key sends one round trip less** (`Elarion.Sql.PostgreSql`). The claim of the key and the end of the
  claim's own lock timeout go to PostgreSQL together. Nothing changes for an application.
- **The validation attributes of a setting are enforced** (`Elarion.Settings`, `Elarion.Generators`, spec 0163) **[BREAKING]**. An
  attribute such as `[Range]` on a `[Setting]` property, or on a member of the record that is its value, had no effect. Every write
  through `ISettingsManager` is now refused a value that breaks one (`settings.invalid_value`). A value that is stored or deployed is read
  as before. **What to do:** return the refusal of a write as you return `settings.pinned`, and declare the code with
  `[ProducesError(SettingErrorCodes.InvalidValue, ErrorKind.Validation)]`. A constant default that breaks its own limit is the new
  build error `ELSDEF009`. A setting whose record has attributes on its members lies in the namespace of a module (`ELVAL004`), and
  the application references `Elarion.Validation` (`ELVAL002`). An `ISettingsManager` of your own implements `SetJsonAsync` and
  `CheckAsync`, and an `ISettingDefinitionCatalog` of your own `IsModuleOn`. The version 0 given to `ResetAsync` expects that nothing is stored; it was a conflict in every case. See
  [Limits](https://elarion.wimmesberger.dev/docs/concepts/settings#limits).
- **A search provider gets a context** (`@swimmesberger/elarion-ui-headless`, spec 0164, ADR-0317) **[BREAKING]**. `SearchProvider.search` takes
  `(text, { signal, transport, can })` instead of `(text, signal)`, and a hit may name its module and params, so its path is relative to where
  the application mounted the module. Write `search: (text, { signal }) => …` where you used the signal. The navigation items of the Jobs,
  Devices and DeviceUpdates packages name the section `elarion.operations`: a shell that groups its items by section contributes
  `operationsSection` or uses `navigationTree`, which shows an item of an unknown section at the top.
- **The audit trail is found by trace id** (`Elarion.Auditing`, spec 0164, ADR-0318). The migration stream `Elarion.Auditing` adds an index,
  built without holding up a write, so the first start after the update takes longer on a large trail.
- **A record of the audit trail names no tenant, and neither does its seal** (`Elarion.Abstractions`, `Elarion.Auditing`, ADR-0327)
  **[BREAKING]** for an application that runs a build of `main` from 2026-12-29 or later; no release had it. `AuditRecord.TenantId`,
  `AuditTrailItem.TenantId`, both `TenantNotCovered` and the column `tenant_id` of the CSV export are gone: the store a record is in says
  whose it is. A call refused in an unknown or suspended tenant is in the application's own store, with the tenant's name as the detail
  `tenant`. **Seals that such a build made no longer verify**, in a host without tenants too: `IAuditTrailVerifier` answers that the
  signature of the first one does not verify. Seals from before 2026-12-29 do. No release could seal. **What to do** where you sealed
  with such a build: verify and export the trail with it before you update. Then, if you accept a chain that starts anew, set `seal_no`
  to `NULL` in `elarion_audit_log` and delete the rows of `elarion_audit_seals`, in each store, and in the application's own store in
  `elarion_catalog_audit_log` and `elarion_catalog_audit_seals`.
- **The id of a workflow's step is another one** (`Elarion.Workflows`, spec 0165), for an application that runs a build of `main` from
  before this change; no release had workflows. It has the time of its run in front, so a step's job is listed among the jobs of its time.
  Recorded steps keep theirs. A step that was tried before the update and is tried again after it, or after a rollback, has two ids,
  so another system that was given the first as an idempotency key does the work again. **What to do:** where a `[NoTransaction]`
  step or its job hands its id (`IJobContext.JobId`) to another system, let the runs that are in such a step finish it before you update.
- **The operations on workflow runs are the module `Workflows`** (`Elarion.Workflows`, `Elarion.Jobs`, spec 0165, ADR-0317)
  **[BREAKING]** for an application that runs a build of `main` from before this change; no release had workflows. They were a
  part of the module `Jobs`. Their names stay (`workflows.runs.*`). **What to do:** name the module,
  `[assembly: OptInModules("Jobs", "Workflows")]`, and grant its sets: `ElarionPermissionSets.Jobs` no longer holds a permission on
  runs, so a role that operates runs gets `ElarionPermissionSets.Workflows.Operate`, or `Workflows.Read` to look. The constants are
  on `WorkflowsModule` (`WorkflowsModule.CancelRun`), and an MCP tool selection that names `Jobs` names `Workflows` too. A module that
  references the package of an opt-in module is no longer reported by `ELMOD018`. See
  [Operating workflows](https://elarion.wimmesberger.dev/docs/capabilities/operating-workflows).
- **The operations of a package are a module the host names** (`Elarion.Abstractions`, `Elarion.Generators`, `Elarion.Jobs`,
  `Elarion.Devices`, `Elarion.Devices.Updates`, spec 0165, ADR-0317) **[BREAKING]** for an application that runs a build of `main`
  from before this change; no release had these modules. A host that references one of these packages no
  longer has its operations, permissions, client event and page by the reference alone. **What to do:** name the modules the
  application uses on the host's assembly, `[assembly: OptInModules("Jobs", "Devices", "DeviceUpdates")]`. Naming one also registers
  the store its operations need. A host that names their
  permission sets (`ElarionPermissionSets.Jobs`) does not compile without the line; one that grants a set by its name in a string
  does not start; one that only calls the operations gets `404`; and one whose MCP tools or agents name the module does not start, with a message that says so. Jobs, devices and device updates work without the module, so a host that switched it off with `SwitchableModules` and
  `Modules:Jobs:Enabled` removes both. `[AppModule("Name", OptIn = true)]` declares such a module of your own package. A wrong
  name is `ELMOD036`, and `composition` lists what the host could name as `availableModules`. See
  [Opt-in modules](https://elarion.wimmesberger.dev/docs/concepts/modules#opt-in-modules).
- **A generated client passes what only a newer server sends** (`@swimmesberger/elarion-client-generator`, spec 0162, ADR-0316). A page that
  stays open through a deployment used to lose a whole list over one enum value it did not know. In a result, an event and the data of a
  declared error, an unknown enum value, an unknown kind of a union with a discriminator, an unknown member and a value outside a declared
  limit now pass. Params are checked as before, and the TypeScript types go on naming the known values only. **Breaking**: an answer that
  does not fit throws `RpcResultValidationError` (`method`, `readOnly`, `fieldErrors`), whose `cause` is the `ZodError` that was thrown until
  now, so write `error instanceof RpcResultValidationError` instead of `error instanceof ZodError`. An answer is no longer checked for
  limits. Its schema has no `z.enum`, so take a list of values from the schema of the params instead of `.options`. Generate the clients
  again. See [Result validation](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#result-validation).
- **A job whose stored command cannot be read ends as `job.unreadable` after an hour**, not at the first try (`Elarion.Jobs`, ADR-0315).
  **Breaking** for a layer of your own over the queue or a journal: a `QueueHandlerDescriptor.OpenAsync` or
  `JournalConsumerDescriptor.OpenAsync` that throws now says that the message cannot be read, so move what may fail for another reason to
  `DispatchAsync`.
- **A workflow run whose input a build cannot read stalls** (`Elarion.Workflows`, ADR-0315) instead of ending as failed with
  `workflow.input_unreadable`, and goes on when a node of a build that reads it starts. **Breaking**: let an alert on failed runs watch
  stalled ones too. See
  [Deploying while runs are in flight](https://elarion.wimmesberger.dev/docs/capabilities/workflows#deploying-while-runs-are-in-flight).
- **Fewer packages: one per feature, its store included** (spec 0154, ADR-0305) **[BREAKING]**. 25 packages went into the one they serve, and two
  have a new name. Namespaces, types, registration methods, migration streams, tables and configuration keys stay as they are, so code
  compiles once the references are replaced, and an existing database has nothing to migrate.

  | Remove the reference to | Reference instead |
  |---|---|
  | `Elarion.Paging`, `Elarion.Migrations` | `Elarion.Sql` |
  | `Elarion.Sql.Tenancy` | `Elarion.Tenancy` |
  | `Elarion.Idempotency.PostgreSql`, `Elarion.Authorization.PostgreSql`, `Elarion.Coordination.PostgreSql` | `Elarion.Sql.PostgreSql` |
  | `Elarion.Settings.Sql`, `Elarion.Settings.Configuration` | `Elarion.Settings` |
  | `Elarion.AppPasswords.PostgreSql` | `Elarion.AppPasswords` |
  | `Elarion.WebDav.PostgreSql`, `Elarion.CalDav`, `Elarion.CardDav` | `Elarion.WebDav` |
  | `Elarion.WebPush.Sql` | `Elarion.WebPush` |
  | `Elarion.Agents.PostgreSql` | `Elarion.Agents` |
  | `Elarion.DataProtection.PostgreSql` | `Elarion.DataProtection` |
  | `Elarion.Connections.PostgreSql`, `Elarion.Connections.Tcp` | `Elarion.Connections` |
  | `Elarion.Blobs.Tus` | `Elarion.Blobs.AspNetCore` |
  | `Elarion.EntityFrameworkCore.UnitOfWork`, `Elarion.Migrations.EntityFrameworkCore`, `Elarion.Authorization.EntityFrameworkCore` | `Elarion.EntityFrameworkCore` |
  | `Elarion.Messaging.InMemory` | `Elarion` |
  | `Elarion.Testing.Sql`, `Elarion.Connections.Simulation` | `Elarion.Testing` |
  | `Elarion.Connections.AspNetCore.Simulation` | `Elarion.Testing.AspNetCore` |
  | `Elarion.Auditing.PostgreSql` (new name) | `Elarion.Auditing` |
  | `Elarion.Identity.PostgreSql` (new name) | `Elarion.Identity` |

  Remove an old reference also where the new package is there already: the old one stays on nuget.org at its last version and brings
  the same types a second time. `Elarion.AppPasswords` and `Elarion.WebDav` now bring `Npgsql`. See [Packages](https://elarion.wimmesberger.dev/docs/reference/packages).

  Two of the moves show beyond the references:
  - **`db status` compares the model of every EF Core context the host registers** with the schema snapshot, and fails on a difference. Until now it
    did so only with `Elarion.Migrations.EntityFrameworkCore` referenced. Correct the model or the script it names; see
    [An EF Core model and the snapshot](https://elarion.wimmesberger.dev/docs/capabilities/migrations#an-ef-core-model-and-the-snapshot).
  - **The in-memory event bus no longer brings `Elarion.Sql`.** A project that used the SQL session and had it only through
    `Elarion.Messaging.InMemory` references `Elarion.Sql` itself. The host still names the bus with `AddElarionInMemoryEventBus()`.
- **A store is registered because it is used, not because its package is referenced** (spec 0155, ADR-0306) **[BREAKING]**. An attribute
  (`[Idempotent]`, `[Auditable]`, `[Job]`, `[Queue]`, a declared setting, a filter with `Shared = true`) or a constructor parameter
  (`IJobs`, `IQueue<T>`, `ISettingsManager`, `IAppPasswords`, `IDevices`, …) on a type of a composed module, a kernel service or a class
  of the host's project registers the store with its tables and its worker. What to do:
  - **Declare what the build does not see.** A host that uses jobs, queues, journals, workflows, durable objects, client commands or the
    integration event bus only in a minimal API, a middleware, through `GetRequiredService` or in a library's class it registers by hand adds
    `elarion.DeclareUse(ElarionCapability.Jobs)` to `builder.AddElarion(…)`. Without it the container says that the service is not registered.
  - **Remove calls that are no longer needed:** `AddElarionSettings()`, `AddElarionSqlSettings()`, `AddElarionPostgreSqlAppPasswords(…)`,
    `AddElarionPostgreSqlResourceGrants()`, `AddElarionPostgreSqlDevices()` and `AddElarionDeviceUpdates()`, unless they set options. They still
    work, and a host without `AddElarion` keeps them.
  - **Tables that nothing uses any more stay in the database** with their history, and nothing reads them. Drop them when you like.
  - **A few tables are new.** A host on PostgreSQL with a handler that consumes integration events has `elarion_idempotency_keys`, also on the durable
    bus, which leaves it empty; and a module that is switched off has its tables. An application with a schema snapshot writes it anew with `db snapshot`.
  - A host that publishes integration events and has no bus is refused at start, where it failed at the first publish, and so is one that injects
    another contract whose package is missing, unless it registers the contract itself. A module that is switched off refuses no host.
  - **Rebuild a module that ships as a package.** One built before records no constructor parameter, so a store it only injects is not
    registered. Until it is rebuilt, the host states the use with `DeclareUse`.
  - A store of your own, or a single service such as `IDeviceCredentials` or `IResourceAuthorizer`, is registered **before** `AddElarion` to stay.
- **Stores read their section of the configuration themselves** (spec 0155) **[BREAKING]**. These methods lose their `configuration` parameter
  and take only `Action<TOptions>`: `AddElarionQueues`, `AddElarionJournals`, `AddElarionJobs`, `AddElarionWorkflows`,
  `AddElarionAppPasswords`, `AddElarionPostgreSqlAppPasswords`, `AddElarionWebDav`, `AddElarionPostgreSqlWebDav`, `AddElarionCalDav` and
  `AddElarionCardDav`; `AddElarionDurableObjects` and `AddElarionDurableEvents` take nothing. Delete the argument
  (`builder.Configuration`, or `builder.Configuration.GetSection("WebDav")`). The sections are `AppPasswords`, `WebDav`, `CalDav` and `CardDav`,
  and those of `Elarion:` as before; a host that bound another section renames it. The configuration wins over code, and it no longer matters
  which call comes first, or whether it stands before `AddElarion` or after it. That holds for `AddElarionPostgreSqlIdempotency` and
  `AddElarionPostgreSqlAuditing` too, whose options were ignored after `AddElarion`.
- **A calendar or address-book source brings its store** (`Elarion.WebDav`, spec 0155). `AddElarionPostgreSqlWebDav()` is needed only to set options in
  code. An application with live sources alone has no store and no table.
- **The master key moves the key ring into the database, not the reference** (`Elarion.DataProtection`, spec 0100, ADR-0306) **[BREAKING]** for a host on a
  build of `main`. The package that protects columns now also holds the store of the key ring. A host that references it, sets no master key and keeps
  its key ring with `PersistKeysTo…` starts and keeps it there; it is refused only when the database already holds a key ring. On SQLite
  a host is refused outside Development only when it sets a master key.
- **Smaller breaks of the two changes above.** `MigrationOptions.HistoryTableName` refuses a name that is no plain identifier where it is set, not when
  the plan runs. `AddElarionMigrations()` without any step is valid and logs it, where it used to refuse the start: a host may use no store yet. `IJobContext`, `IDeviceLinks` and `IElarionBuilder` have new members, for an implementation of your own.
  `ElarionHostRequirement.Service` is the name of the service as a `string` instead of its `Type`; write `requirement.Service` for
  `requirement.Service.Name`. `AddElarionDeviceUpdates()` without a public key no longer throws; the host is refused at start.
- **A host is one node unless it says that it has several** (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`, `Elarion.Sql.PostgreSql` and every
  package that tells other nodes something, ADR-0300, spec 0150) **[BREAKING]** for a host with more than one process on its database, a worker
  beside the web application included. **What to do:** set `Elarion:SeveralNodes` to `true` on every node. Without it a node tells the others
  nothing: a job, message or journal entry waits until they look by themselves (after a second, or up to 30 seconds when the node that sent it runs no worker), a client
  call to a client of another node is `client.not_connected`, a withdrawn sign-in ends the connections of other nodes up to a minute later, and a change to a device or a
  client command reaches them up to five minutes later. Nothing is lost or done twice. A node that finds another one a minute after its start logs a warning that names the setting. In return a host of one node holds no listening connection
  and sends no `NOTIFY`. See [Several nodes and hints](https://elarion.wimmesberger.dev/docs/capabilities/node-hints).
- **A host of one node leaves its database alone while nothing happens** (`Elarion.Queues`, `Elarion.Journals`, `Elarion.Jobs`, `Elarion.Devices`, `Elarion.ClientCommands`, ADR-0322). With queues
  and a journal it sends 17 statements a minute instead of 200 on PostgreSQL. A worker looks when a commit of the process tells it to, when the next message comes due, and every 30 seconds
  in any case; once a second it only looks where `Elarion:SeveralNodes` is set, while another worker is registered in the database, and on SQLite. A message starts as fast as before. What to know:
  - **`Elarion:Queues:PollingInterval`** is on such a host how late a message that was due later may start, and no longer how often the database is asked. `Elarion:Journals:PollingInterval` likewise.
  - **A waiting message that you insert by hand**, past `IQueue<T>`, starts within 30 seconds instead of one.
  - **`Device.LastSeenAt`** is answered from memory and written every five minutes and at a stop, so the column `last_seen_at` lags behind, and a crash may lose those minutes. A
    device that was not heard since the start of the process is marked offline up to seven minutes after its limit instead of 90 seconds, and so is every device while a second process
    is connected to the database; otherwise in time as before.

  See [What one node leaves out](https://elarion.wimmesberger.dev/docs/capabilities/node-hints#what-one-node-leaves-out).
- **A cached answer leaves every node with the commit of the command that changes it** (`Elarion`, `Elarion.Abstractions`, `Elarion.Generators`, ADR-0301, spec 0150)
  **[BREAKING]**. Until now a command evicted on its own node only, so a page that was told to query again could get the old value from another one for as long as
  the entry lived. `[Cacheable]`, `[CacheInvalidate]`, `[Reads]` and `[Writes]` stay as they are. **What to do:**
  - **Remove the packages `Elarion.Caching` and `Elarion.Caching.PostgreSql`**, and with them `AddElarionPostgreSqlHandlerCaching` and any `HybridCache` or `IDistributedCache` that was there for the
    handler cache. The cache is part of `Elarion` and every host has it. Drop the table `elarion_cache` when no node of the old version runs any more.
  - **With several nodes set `Elarion:SeveralNodes`** (above), on a host that only runs jobs too.
  - **Add the response type of a cached query to a JSON context** if it is in none. Every result is kept as JSON.
  - **An `IHandlerCache` of your own:** `InvalidateAsync` is `InvalidateWithCommitAsync` and is called inside the command's transaction, before the commit, where it was called after it. Hand the eviction to
    `ICommitHints` and evict when the hint arrives. `GetOrCreateAsync` takes an `IHandlerCachePolicy<TRequest, TResponse>`, which also turns the response into bytes and back; `IHandlerCachePayloadPolicy` is gone.

  What else is different: a rollback and a preview evict nothing, an `[Idempotent]` command's replayed answer neither. A handler that read before the commit and ends after it no longer puts the old
  value back. Inside a transaction a cached query runs its handler. A node takes at most 64 MB for its results (`Elarion:Caching:MemoryLimitMegabytes`), and a result above 1 MB is not kept. Results do not
  survive a restart. While nodes of the old and the new version run side by side, they do not evict each other's results. `ElarionCapability.Caching` is gone. See [Caching](https://elarion.wimmesberger.dev/docs/capabilities/caching).
- **A request with `Cache-Control: no-cache` or `max-age=0` gets an answer that has every change so far** (`Elarion`, `Elarion.AspNetCore`, `@swimmesberger/elarion-client-generator`, spec 0150),
  also from a node that has not heard of the last commit yet, and still from the cache when the result holds. The generated client asks for five seconds after a command, a client event and a
  reconnect: **generate it again**, and let a `fetch` of your own pass the whole `init` on. Jobs, event consumers and an agent's tool calls always get a current answer. An `IHandlerCache` of
  your own reads the new `ICacheFreshness`. See [Ask for a current answer](https://elarion.wimmesberger.dev/docs/capabilities/caching#ask-for-a-current-answer).
- **Client events reach every node without a package of their own** (`Elarion.ClientEvents`, ADR-0300, spec 0150) **[BREAKING]**. With `Elarion:SeveralNodes` an
  event goes to all nodes over the channel they share, and always after the evictions of the commits before it, so the page it tells does not read an old cached
  result. On one node it is delivered in the process, of any size. Publishing no longer waits for the database. **What to do:**
  - **Remove the package `Elarion.ClientEvents.PostgreSql`** and the call `AddElarionPostgreSqlClientEvents`, and set `Elarion:SeveralNodes` on a host of several nodes. `PostgreSqlClientEventOptions` has
    no successor: two applications in schemas of their own do not hear each other, and `Elarion:Hints:Scope` separates others.
  - **Instead of an `IClientEventBroadcaster` of your own** register an [`INodeHints`](https://elarion.wimmesberger.dev/docs/capabilities/node-hints#replace-the-channel), which carries everything
    the nodes tell each other. `IClientEventLocalDelivery` is gone too.
  - **Put `[PublishedOnEveryNode]` on a contract that each node publishes for its own subscribers,** such as live values every node reads from the same feed. Its events
    stay on their node; without it each would reach every browser once per node.

  Nodes of the old and the new version hear each other's events during a deployment. See [Client events](https://elarion.wimmesberger.dev/docs/capabilities/events/client-events#several-nodes).
- **A changed setting reaches every node without a package of its own** (`Elarion.Settings`, ADR-0300, spec 0150) **[BREAKING]**. With
  `Elarion:SeveralNodes` a write fires the watches of all nodes over the channel they share, with its commit and only then. The node that wrote has heard it when the
  unit of work ends. A watcher that throws no longer keeps the others from being called, and the warning at the start of every host with the SQL store is gone. **What to do:**
  - **Remove the package `Elarion.Settings.PostgreSql`** and the call `AddElarionPostgreSqlSettingsChanges`, and set `Elarion:SeveralNodes` on a host of several nodes.
    `PostgreSqlSettingsChangeOptions` has no successor: two applications in schemas of their own do not hear each other, and `Elarion:Hints:Scope` separates others.
  - **In an `ISettingsStore` of your own** replace `ISettingsChangePublisher.Publish(scope, key)` with
    `ICommitHints.SendAsync(SettingsChangeHint.Channel, SettingsChangeHint.Write(scope, key), ct)`, or with `INodeHints` when the store is no part of the unit of work.
  - **Instead of an `IEfCoreSettingsChangeNotifier` or `ISqlSettingsChangeNotifier` of your own** register an [`INodeHints`](https://elarion.wimmesberger.dev/docs/capabilities/node-hints#replace-the-channel).

  Nodes of the old and the new version hear each other's changes during a deployment. See
  [When a change is told](https://elarion.wimmesberger.dev/docs/concepts/settings#when-a-change-is-told).
- **`ISqlHints` is `INodeHints`** (`Elarion.Abstractions.Coordination`, ADR-0300) **[BREAKING]** for an application that used the seam. It is always registered,
  also without PostgreSQL. `Send(channel, text)` replaces `ISqlHints.Send`; `SendAsync` waits until the hint is out. `ISqlHintListener` is
  `INodeHintListener` and may also hear `Interrupted`. New beside it: `ICommitHints` sends a hint with the commit, and `CatchUpAsync` says
  whether the node has heard everything. Hints arrive in the order of the commits, a failed send is tried again for a minute, and a stopping node sends what waits. Behind a pooler in
  transaction mode name a direct connection with `Elarion:Hints:ConnectionString`; the log says when that is needed. Two applications in schemas of their own no longer hear each
  other. `ISignInRelay` and `ISignInRelayListener` are gone; the sign-in checks use the hints. The meter `Elarion.Hints` is new.
- **The application name of a PostgreSQL connection has a mark behind it** (`Elarion.Sql.PostgreSql`, ADR-0300), ` elarion:{scope}:{node}`, by which nodes find each other in
  `pg_stat_activity`. Search for the beginning of the name where you filter by it.
- **Everything over `IQueryable` or an expression is in `Elarion.EntityFrameworkCore`** (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`,
  spec 0152, ADR-0303) **[BREAKING]**. Reference that package in the project that writes the queries and change the `using` lines; no
  member changed:

  | Types | Before | Now, all in `Elarion.EntityFrameworkCore` |
  | --- | --- | --- |
  | `IQueryAuthorizer<T>`, `IPrincipalQueryAuthorizer<T>`, `QueryAuthorizers`, `WhereAuthorized` and its variants, `QuerySets`, `IPrincipalDirectory<TKey>`, `PrincipalRole<TKey>`, `PrincipalClaim<TKey>` | `Elarion.Abstractions.Authorization` | `using Elarion.EntityFrameworkCore.Authorization;` |
  | `Rule`, `Expr`, `Expand()` | `Elarion.Expressions` in `Elarion` | `using Elarion.EntityFrameworkCore.Expressions;` |
  | `SortMap<T>`, `SortKeySelector<T>`, `SortNulls`, `[Keyset<T>]`, `IKeysetDefinition<T>` | `Elarion.Paging` | the namespace stays `Elarion.Paging` |

  `[ResourceFilter<T>]`, `[RequireResource]`, `SqlSortMap<T>` and `ISqlPrincipalDirectory<TKey>` did not move. An
  application on the SQL session changes nothing.
- **An EF Core context on the SQL session begins no transaction of its own** (`Elarion.EntityFrameworkCore`, spec 0152,
  ADR-0303) **[BREAKING]** for a context registered with `UseDbContext` or `AddElarionDbContext`. `db.Database.BeginTransactionAsync()`
  throws and names `IUnitOfWork.BeginAsync`: the session, the framework's stores and the other contexts were never in such a transaction.
  Begin the unit of work, or let the command's own transaction do it. `Database.EnsureCreated()` and `Database.Migrate()` throw as well;
  the [migration plan](https://elarion.wimmesberger.dev/docs/capabilities/migrations) makes the schema, and a test that wants
  `EnsureCreated` calls it in a unit of work or on a context built by hand. `SaveChanges`, `ExecuteUpdate`, `ExecuteDelete` and the bulk
  verbs work as before, and a context registered with `AddDbContext` is not touched.
- **`RunEachInTransactionAsync` on the unit of work refuses a context with unsaved changes, and the first item reads afresh**
  (`Elarion.Sql`, spec 0152). The first item would have committed what the job changed before the list. What the contexts on the session
  track is also forgotten before the first item, not only after each one, so an entity loaded before the list is detached. A participant of
  your own (`ISqlSessionParticipant`) can name what it holds in the new `PendingChanges`.
- **`db dump` and `db snapshot` refuse a `--database` that has a migration history** (`Elarion.Sql`, spec 0152) **[BREAKING]**.
  The option asks for an empty database. On one where the plan had run, nothing ran again: `db dump` wrote a script of what was there,
  and `db snapshot` recorded tables without their stream. Both now end with exit code 1. A pipeline that passes the same database each
  time creates it anew, or leaves the option out where the role may create a database.
- **BREAKING: an actor takes no scoped service in its constructor** (`Elarion.Generators`, spec 0157, ADR-0323). `ISqlSession`, a
  `DbContext`, `IDurableObjects`, `IQueue<T>`, `IJobs`, `IHandlerSender`, `IServiceProvider` and every other service the build knows to be scoped or
  transient are the error `ELACT015` there. Such a service stayed with the actor until it passivated, and its database session kept a
  pooled connection for that long, so as many active actors as the pool has connections stopped the application. Move the parameter to
  the methods that use the service and mark it with `[FromServices]` (see Added). A `[Service]` of your own without state becomes
  `[Service(Scope = ServiceScope.Singleton)]`.
- **A singleton handler that takes a scoped service of a package is told so** (`Elarion.Generators`). The build knows the lifetime of
  every public service the packages register per scope, so `IJobs` or `IQueue<T>` in a `[HandlerScope(ServiceScope.Singleton)]` handler is
  `ELSG011` (it is scoped) and no longer `ELSG012` (its lifetime is unknown). Both are errors.
- **An actor consumes no event and no journal** (`Elarion.Actors`, `Elarion.Abstractions`, `Elarion.Messaging.Journals`,
  `Elarion.Journals`, spec 0157, ADR-0309) **[BREAKING]**. A delivery reaches one node, and each node has an actor of its own for a
  key, so the event changed the memory of whichever node ran it. `[ConsumeEvent]` in an `[Actor]` fails the build with `ELACT014`,
  `[ConsumeJournal]` is an attribute of classes only, and `[ActorKey]`, `JournalConsumerDescriptor.RoleOf`,
  `EventSubscriptionDescriptor.ResolveDeliveryRole` with `EventDeliveryRoleResolver` and the diagnostics `ELACT008` to `ELACT010` are gone. **What to do:** move the
  method into a handler with `[ConsumeEvent]` or `[ConsumeJournal]` that writes a row or calls a
  [durable object](https://elarion.wimmesberger.dev/docs/capabilities/durable-objects). Work for the one node that owns something live is
  a message or a job the handler sends with `EnqueueOptions.Role`. **Keep the consumer's name,** or the handler begins with what is
  published from its first start on. A `[ConsumeJournal]` handler takes the name the method had. A method with `[ConsumeEvent]` and
  without a `Name` was called `events.`, its class with the namespace, and the method, so the handler says
  `[ConsumeEvent(Aliases = ["events.Shop.Orders.OrderActor.OnPaid"])]`. **Deploy it in this order** if the actors had a home or shards,
  because their deliveries are bound to a role that nobody holds any more. They would wait without a warning.

  1. Stop what publishes, let the former version go on delivering, and wait until this answers 0, in each tenant's store too:
     `SELECT count(*) FROM elarion_queue_messages WHERE role IS NOT NULL AND (queue = 'events' OR queue LIKE 'journal:%')`.
  2. Stop the former version, and start the new one.
  3. If you could not stop what publishes, free what is left when no process of the former version runs any more. `actors` is the default
     name of the role and of the shards' prefix:

     ```sql
     UPDATE elarion_queue_messages SET role = NULL
     WHERE (role = 'actors' OR role LIKE 'actors:partition-%') AND (queue = 'events' OR queue LIKE 'journal:%');
     ```

  See [Events and actors](https://elarion.wimmesberger.dev/docs/concepts/actors/runtime#events).
- **A position in a `StreamHub` names its hub** (`Elarion`, `Elarion.AspNetCore`, spec 0157, ADR-0309) **[BREAKING]**. Every hub
  counts from 1, so a browser that reconnected at another node or after a restart asked for what follows number 5000 and got no
  greeting and no sign that the stream was another one. The position is a `StreamPosition` now, the hub and the number, and a hub
  answers a position of another one as it answers a new reader. **What to do:** `StreamItem<T>.Position` in place of a number you
  keep (`Sequence` still reads the number); `StreamSubscribeOptions.ResumeAfter` in place of `ResumeAfterSequence`;
  `StreamHub<T>.LastPosition` in place of `LastSequence`; the delegate of `MapElarionStream` and an actor's `Watch` take a
  `StreamPosition?` in place of a `long?`. The `id:` of an event is a text such as `3f9c0a51d27be846-5000`, and a client that
  parsed it as a number keeps it as it is. In JSON the position is the same text. A stream from a journal keeps its numbers. See
  [Ordered streams](https://elarion.wimmesberger.dev/docs/capabilities/events/streams).
- **An app password store says whose app passwords it deleted, and reads many at once** (`Elarion.AppPasswords`, spec 0141) **[BREAKING]**
  for an application with an `IAppPasswordStore` of its own. `RemoveAsync` returns the `AppPasswordOwner` of the deleted app password, or
  null, in place of a `bool`; `RemoveHeldAsync` returns one owner for each deleted one, in place of their number; the new `FindManyAsync`
  reads the app passwords with the given ids in one statement, each as `FindByHashAsync` does. `IAppPasswords` stays as it is.
  `Elarion.AppPasswords` now depends on `Elarion`.
- **Breaking: `EachInTransactionResult` is in the namespace `Elarion.Sql`** (package `Elarion.Sql`; before the namespace
  `Elarion.EntityFrameworkCore.UnitOfWork`), because the unit of work's `RunEachInTransactionAsync` answers with it too.
  Code that names the type adds `using Elarion.Sql;`; code that writes `var` changes nothing.
- **Jobs run on the queues** (`Elarion.Jobs`, `Elarion.Queues`, `Elarion.Abstractions`, ADR-0275) **[BREAKING]** for an
  application that runs a build of `main` from before this change; no release had jobs. Handlers, `[Job]`, `IJobs`,
  `ISchedules`, the operations and the page stay as they are.
  - **Settings:** how jobs run is configured on the queues: `Elarion:Jobs:RunWorker`, `PollingInterval`, `WakeOtherNodes`
    and `ShutdownGrace` move to `Elarion:Queues`, `MaxConcurrentJobs` becomes `Elarion:Queues:MaxConcurrency`, and
    `Elarion:Jobs:Queues:{name}` becomes `Elarion:Queues:ByName:{name}`. In code, `AddElarionQueues` takes them, with
    `QueuesOptions` and `QueueOptions` in place of `JobsOptions` and `JobQueueOptions`. `Elarion:Jobs` keeps
    `SucceededRetention` and `FailedRetention`. An old key is not read any more.
  - **Telemetry:** the span of an attempt is `queue job:{name}` of the source `Elarion.Queues`;
    `JobTelemetry.ActivitySourceName` is gone. `elarion.jobs.started`, `.start_delay` and `.waiting` are gone:
    `elarion.queues.started`, `.start_delay` and `.waiting` count them by queue.
  - **Tables:** the migration streams `Elarion.Jobs` and `Elarion.Jobs.Catalog` start again at version 1 with other tables. Let the
    old build finish its jobs, then drop `elarion_jobs`, `elarion_job_workers`, `elarion_job_schedules`, `elarion_job_once`,
    `elarion_job_queue_pauses`, `elarion_job_queue_holds` and `elarion_jobs_schema_history` (under a store per tenant in every tenant's store, and those
    that begin with `elarion_catalog_job` in the catalog) before the new build starts.
  - **Attempts:** a postponed start does not count in `JobInfo.Attempts` and `IJobContext.Attempt`, and
    `IJobContext.Attempt` starts at 1 again after an operator's retry.
- **Integration events are kept in a journal and delivered to each consumer on its own** (`Elarion.Messaging.Journals`,
  new; `Elarion.Abstractions`, `Elarion.Generators`, `Elarion`, `Elarion.Testing`, spec 0127,
  ADR-0275) **[BREAKING]**. A host that references the package and has a SQL database has a durable `IIntegrationEventBus`
  without registering one. A publish appends one entry in the caller's transaction, whoever listens; each `[ConsumeEvent]`
  consumer reads it from a position of its own and gets it as a message of the queue `events`. No publisher and no consumer
  changes its code.
  - **Each consumer fails, waits and is retried alone.** An error that a retry cannot heal fails the delivery at once, where
    the outbox tried every error ten times.
  - **A consumer in the handler form takes effect once** in its own transaction and needs no idempotency store. The method
    form and `[NoTransaction]` run at least once.
  - **An event starts milliseconds after its commit** (5 to 6 ms in the median on one node) instead of at the next poll of
    the outbox (about 530 ms).
  - **An event without a consumer is kept too,** for seven days, so an event published while an old build runs reaches a
    consumer that only the new build has.
  - **Events in order:** an event type of a `[Journal]` goes to that journal under its key. `[ConsumeJournal]` reads it in
    order, `[ConsumeEvent]` as before.
  - **`[JournalEntry("name", Aliases = …)]` on an event** gives it a stored name of its own; without one it is stored under
    its full type name, so name an event, or list its former name, before you rename or move its type.
  - **Places of their own:** a node runs ten deliveries at once beside its other messages;
    `Elarion:Queues:ByName:events:PerNode` sets another number.
  - **Events are durable on SQLite too.**
  - **The build writes JSON metadata for every event a module declares,** also in its contract assembly, since an event
    nobody consumes is stored too. `ELRPC016` reports one whose metadata is missing at the module's class.
  - **`[ConsumeEvent(Name = …, Aliases = …)]`** names a consumer of integration events. Its position and its waiting
    deliveries are found by this name, so name a consumer, or list its former name, before you rename or move its class
    (`ELEVT008` reports a name that cannot be used).
  - **`host.Events`** lists the events a test published and delivers them.
  - **What to change:** reference `Elarion.Messaging.Journals` in a host that publishes or consumes integration events; one
    that composes a `[ConsumeEvent]` consumer and has no bus refuses to start and names the package. `Order` on a consumer of
    integration events has no effect any more, and `ELEVT007` reports it. A host that wants its events in memory calls
    `AddElarionInMemoryEventBus()`; one that called it only for the domain events calls `AddElarionDomainEventBus()`.
- **Nodes take jobs side by side on PostgreSQL** (`Elarion.Jobs`, spec 0068, ADR-0260). A worker's claim no longer waits
  for the claims of the other nodes, unless a job with a `[JobKey]` is due first or a queue has a limit across nodes, and a
  claim of one queue is one round trip instead of four. On the machine of the measurements ten nodes with handlers that do
  nothing start 5,444 to 5,609 jobs per second instead of 3,643 to 3,741, and one node 2,705 to 2,901 instead of 2,435 to
  2,662. Limits, keys, pauses and holds stay exact. A due job with a key can start one claim after jobs without one that are
  due later, and a job whose enqueue committed late can start up to a second later. SQLite is unchanged. What to do:
  nothing; give jobs with a key a queue of their own where many starts per second matter.
- **An authorizer receives permission requirements** (`Elarion.Abstractions`, spec 0134, ADR-0283) **[BREAKING]**.
  `AuthorizationRequirements.Permissions` is a list of `PermissionRequirement`, `Permission` and `AnyOf`, instead of strings.
  What users must do: nothing with the default authorizer or one that wraps `ClaimsAuthorizer`. An `IAuthorizer` of your own
  admits a requirement when the caller holds any one of its `Permissions`, and a test that builds requirements writes
  `new PermissionRequirement("x.read")`.
- **A `[RequirePermission]` the generator cannot read is `ELAUTH010`** (`Elarion.Generators`, spec 0134). It used to be left out
  of the permission catalog and the schema, and on a client event out of the topic's requirements, without a word.
- **`Elarion.Devices.PostgreSql` is part of `Elarion.Devices`** (ADR-0280) **[BREAKING]**. Remove the reference to
  `Elarion.Devices.PostgreSql` and keep the one to `Elarion.Devices`; `AddElarionPostgreSqlDevices()` and the tables are the same.
- **Breaking: Typst's errors and warnings are data** (`Elarion.Typst`, spec 0136, ADR-0284). `TypstCompilationException.Diagnostics`
  and `TypstPackageNotFoundException.Diagnostics` were a text and are now a list of `TypstDiagnostic` with the message, the
  place, the hints and, when a PDF standard refuses the content, a `Violation`: a character no font has, a CMYK color,
  transparency, an embedded PDF. The text is in the new `Output`; write `exception.Output` where you logged or searched
  `Diagnostics`. `TypstPdf.Warnings` is such a list too, empty instead of `null`. The exceptions' constructors take both.
- **`Labels` has `formatRelativeTime`** (`@swimmesberger/elarion-ui-headless`, spec 0114) **[BREAKING]**. What users must do:
  nothing with `createLabels`; an application that implements the interface itself adds the method. `ErrorState` now shows
  nothing for `undefined` and `null`, and the messages of a `CommandForm` that belong to no field show in an `Alert`.
- **`ConfirmDialog` waits for a promise, and a per-item decision is answered with radio buttons**
  (`@swimmesberger/elarion-ui`, spec 0112) **[BREAKING]**. An `onConfirm` that returns a promise used to close the dialog at once;
  it now closes when the promise succeeds. What users must do: return nothing from `onConfirm` where the dialog should not
  wait. Tests that press an option of a per-item `DecisionDialog` find it as a `radio` in the group named by its item, not as
  a `button`.
- **Devices take the place of the device pairing services** (`Elarion.Devices`,
  spec 0111, ADR-0269) **[BREAKING]**. The migration makes a device of every stored key and every outstanding
  code; no device is paired again.
  - `AddElarionPostgreSqlDeviceIdentity()` is `AddElarionPostgreSqlDevices()`; `AddElarionDeviceIdentity()` with
    `AddElarionInMemoryDeviceIdentityStores()` is `AddElarionInMemoryDevices()`; `DeviceProvisioningOptions` is
    `DeviceOptions`.
  - **Set `options.AllowDeviceKeys = true` when your devices have keys**, or the host does not start. Only such a host needs
    an `IColumnProtector`.
  - `IDevicePairingService.IssueAsync` is `IDevices.CreateAsync`, once per device, and `IssueCodeAsync`; `RedeemAsync` is
    `PairAsync`, with `Credential = DeviceCredentialKind.Key` for a device key; `RevokeAsync` is `RevokeCodesAsync`. They
    are scoped, return a `Result`, and write in the caller's unit of work instead of committing by themselves.
  - `IDeviceKeyStore.RemoveAsync` is `BlockAsync` or `RetireAsync`. `IPairingCodeStore.DeleteExpiredAsync` has no
    successor: remove the job that calls it. A store of your own implements `IDeviceCredentials`, which is what
    `HmacChallengeVerifier` asks.
  - `DevicePrincipal.Create` takes a `DeviceIdentity` instead of an id, and the principal has a name and roles.
- **A command form's validation messages are written for people** (`elarion-ui-headless`, `elarion-ui`, spec 0119): "Fill this
  in." and "Use at most 200 characters." instead of "Too small: expected string to have >=1 characters". The texts are labels
  under `elarion.validation.` with the limit as a parameter in the shell's locale, so an application translates or overrides
  them with `createLabels`. A validation attribute's own `ErrorMessage` still wins. `createForm` takes `labels` and
  `validateWithSchema` a third argument for the same texts outside a command form.
- **A session section has its type in the client** (`Elarion`, `Elarion.Schema`, `elarion-client-generator`, spec 0119,
  ADR-0274) **[BREAKING]**. The exported schema lists each section of the capability snapshot with the JSON schema of its
  payload, `proxyIdentity` included, and the generated client types `getSection` with it. The wire does not change.
  - A contributor implements `IClientSnapshotContributor<TSection>`: `SectionName` is `static`, and `GetSectionAsync`
    answers `ValueTask<TSection?>`. Register it with `AddElarionClientSnapshotContributor<TContributor, TSection>(resolver)`,
    which throws for a second contributor of a section name.
  - `getSection('tenant')` replaces `getSection<Tenant>('tenant')` and takes only the names the schema lists. Export the
    schema again, regenerate the client and delete the types you kept for the sections; `ClientSnapshotSections` has them.
- **A host on PostgreSQL waits at the start until its database answers** (`Elarion`, spec 0116, ADR-0272) **[BREAKING]**. It
  asks before any other hosted service starts, once a second and for one minute at most, and only while the failure may
  pass; a wrong password ends the start at once. `elarion.WaitForDatabase(limit)` sets another limit. A host that started
  and served without its database now fails its start after a minute: call `elarion.WaitForDatabase(TimeSpan.Zero)`. An
  application's own wait can go. A host that runs as one module (`UseModuleRoles(roles => roles.RunAs = "…")`) asks as its
  login, because the migrations create the module's role only afterwards.
- **The pages of the web UI carry a content security policy** (`Elarion.AspNetCore.WebUi`, spec 0117, ADR-0273)
  **[BREAKING]**. A page runs and loads only what the application serves, and no other site can frame it. A page that calls
  another origin, loads images or fonts from one, or is framed on purpose needs that source in
  `options.ContentSecurityPolicy`, for example `["connect-src"] = "'self' https://storage.example.com"`; an inline script
  in `index.html` moves into a file. A policy the application's own middleware sets stays, and `Clear()` sends none.
- **`WebSocketConnectionHandler.CreateSessionAsync` returns a `WebSocketConnectionAdmission`** (spec 0110) **[BREAKING]**.
  Change the return type to `ValueTask<WebSocketConnectionAdmission>` and return the session as before; write
  `WebSocketConnectionAdmission.Refuse(StatusCodes.Status403Forbidden)` where the handler returned `null`.
- **`TcpSendQueueFullException` is `ClientConnectionSendQueueFullException`** (`Elarion.Abstractions.Connections`, spec 0110)
  **[BREAKING]**, because the WebSocket adapter throws it too. A send that waits longer than 30 seconds for its client now
  ends the connection; set `SendTimeout` to `Timeout.InfiniteTimeSpan` for the former behaviour.
- **The connection contracts say how a connection ended** (spec 0110, ADR-0268) **[BREAKING]**. Write instead:
  `IClientConnectionProtocol.OnClosedAsync(connection, ClientConnectionEnd end, ct)` for `(connection, Exception? reason, ct)`,
  where `end.Failure` is the former `reason`; `IClientConnectionObserver.OnDisconnectedAsync(connection, end, ct)`;
  `IClientConnectionRegistry.UnregisterAsync(id, end, ct)`. A sink of your own implements `CloseAsync`, and `LastHeardAt`: when
  the server last had a sign of the client (spec 0120).
  `WebSocketClientConnection.CloseAsync(ct)` and `TcpClientConnection.CloseAsync()` are now `CloseAsync(reason, ct)`.
  An `IClientConnectionRegistry` of your own implements `RegisterAsync(connection, ClientConnectionRegistration, ct)`. In
  tests, `SimulatedClientConnection.Close()` is `CloseAsync()`, and `AwaitableConnectionObserver.Disconnected` completes with
  the connection and its end. The token a codec receives is no longer cancelled when a close begins but when the link is
  lost or the close timeout has passed. A TCP codec that throws an `OperationCanceledException` of its own now counts, and is
  logged, as a failure.
- **An offset page is one round trip on PostgreSQL** (`Elarion.Sql`, spec 0103, ADR-0263): `QueryOffsetPageAsync` sends
  its count and its rows together, with the same answer and no change to the caller. An empty list now runs the page's
  statement too, so a command listener or an Npgsql span sees both. SQLite is unchanged.
- **`Elarion.Blobs`, `Elarion.Blobs.AspNetCore` and `Elarion.AspNetCore.ProxyIdentity` declare that they are AOT
  compatible**: the trimming and AOT analyzers check them on every build, and CI publishes a host that uses them with the
  PostgreSQL blob store, app passwords and service accounts as a Native AOT binary and calls it against PostgreSQL.
- **Device keys rest encrypted** (`Elarion.Devices`, spec 0101, ADR-0262) **[BREAKING]**:
  `elarion_device_keys` holds each device's HMAC key as a protected value bound to its device id, so a dump or a backup
  signs in as no device. The host needs an `IColumnProtector`, in Development too, or it does not start: reference
  `Elarion.DataProtection`, call `AddElarionColumnProtection()` and persist the key ring, or register a protector of your
  own. Version 2 of the stream `Elarion.Devices` adds the column `protected_key`; the host then encrypts the keys an earlier
  version stored in the clear when it starts, and no device is paired again. Backups taken before still contain those
  keys: pair a device again to replace one. During a rolling deployment a node of the earlier version cannot verify a
  device whose key is already encrypted, and going back to it has the same effect. Losing the key ring now means pairing
  every device again. A stored key that does not open makes `HmacChallengeVerifier.VerifyAsync` throw
  `ColumnProtectionException`. See [How device keys rest](docs/capabilities/devices.mdx).
- **Who calls is decided by what code resolves** (`Elarion.Abstractions`, `Elarion`, `Elarion.Generators`,
  `Elarion.AspNetCore`, `Elarion.WebPush.AspNetCore`, `Elarion.WebDav`, `Elarion.Testing`,
  `Elarion.Jobs`, `Elarion.Workflows`, `Elarion.DurableObjects`, `Elarion.Sql`, spec 0088, ADR-0246, ADR-0247)
  **[BREAKING]** for code written against the unreleased application call of spec 0086. A transport resolves an
  operation's way in (`IOperation<,>`, `IStreamOperation<,>`, see Added), which checks who may call; the application
  resolves the handler (`IHandler<,>`, `IStreamHandler<,>`, `IHandlerSender`), whose pipeline evaluates only resource
  rules (`[RequireResource]`). Nothing marks a call any more. The dispatch by name (the operation wire, MCP, a
  connection, an agent's tool call), the operation gates, `OperationInvoker`, `StreamOperationInvoker`,
  `ConnectionOperationInvoker`, the gRPC invokers, the generated HTTP routes, `ElarionHttpResults.ToStreamResult`, the
  session endpoint, the Web Push endpoints and the CalDAV and CardDAV sources resolve the way in, wherever they are
  called from; the delivery of an event, an actor's turn, a job's run and the framework's own runs (timers,
  buffers, observers, contributors, seeds, migrations, a streamed file's writer) send the handler and mark nothing.
  `OperationRoute.ServiceType` names the way in a route resolves, and `HandlerMetadata.Pipeline` lists the stages of
  the way in. Four values that travelled on the execution flow are fields of scoped services (ADR-0247); a scope serves
  one flow at a time, so code that sends two handlers at once gives each its own scope. See
  [On whose behalf the application acts](https://elarion.wimmesberger.dev/docs/concepts/authorization#on-whose-behalf-the-application-acts).

  **What fails the build, and what to write instead:**

  | Before | Now |
  | --- | --- |
  | `using var call = ApplicationCall.Begin();` | delete it; nothing replaces it. Code that serves no caller sends through `IHandlerSender` |
  | `using var caller = ApplicationCall.Leave();` around a call a custom transport makes | delete it, and resolve `IOperation<,>` (`IStreamOperation<,>`) or send through `IOperationSender` in place of `IHandler<,>` |
  | `ApplicationCall.IsActive` (`Elarion.Abstractions.Pipeline`) | nothing: what the code resolves says who is calling |
  | `ApplicationCallDecorator`, `StreamApplicationCallDecorator`, `ApplicationCallGuardDecorator`, `ApplicationCallThrowingGuardDecorator`, `StreamApplicationCallGuardDecorator` (`Elarion.Pipeline`) | nothing; the generator emits none. An `AuthorizationDecorator` or `StreamAuthorizationDecorator` composed by hand takes `checksCaller` |
  | `[Operation]` on an event consumer | the error `ELAUTH022`: remove it; to let callers run the same work, write an operation with a request of its own and send it from the consumer through `IHandlerSender` |
  | A route, a controller or a middleware that takes `IHandlerSender`, `IHandler<,>` or `IStreamHandler<,>` | the warning `ELAUTH021`, an error under `TreatWarningsAsErrors`: take `IOperationSender`, `IOperation<,>` or `IStreamOperation<,>`; where the route checks its caller itself, suppress it with a reason |

  **What does not fail the build, and what to do:**

  - **A send through `IHandlerSender` outside an operation is the application's.** A handler without `[Operation]`
    runs wherever the application sends it (a hosted service, a seed, after-commit work, a middleware), with nothing
    to begin, and an operation sent that way is not asked who may call it, only its resource rules. A route written by
    hand that sends through `IHandlerSender` is therefore no longer checked: send through `IOperationSender`, which has
    the signatures of `IHandlerSender` and checks the scope's user as the caller.
  - **What looks for a way in refuses a handler without `[Operation]` before it runs**, where a guard answered
    `forbidden` at run time. `IOperationSender.SendAsync` and `ElarionTestScope.SendAsync` throw an
    `InvalidOperationException` that names the request type, `[Operation]` and `IHandlerSender` (in a test, send it
    with `SendAsApplicationAsync`); `ConcurrentCalls.SendAsync` (`Elarion.Testing`) sends through the way in and throws
    the same way (race the application's own sends with `ConcurrentCalls.RunAsync` and `IHandlerSender`); a host whose
    route by name (`OperationDispatcher.Map`) leads to such a handler refuses to start, naming the route; gRPC by type,
    a typed connection call and a custom transport throw, naming the way in they looked for. A handler registered by
    hand has no way in either, and gets none: write a handler that a transport, a DAV source or the Web Push endpoints
    should reach as an `[Operation]` (for one you do not own, an operation with a request of its own that sends it
    through `IHandlerSender`). `Operation<TRequest, TResponse>` is the adapter the generated code puts behind the
    pipeline it builds, which holds the check of who may call; it adds no check of its own, so a handler wrapped in it
    by hand lets every caller in.
  - **`ITenantLoop` is a scoped service** for a singleton that takes it. The loop reads from the scope it is resolved
    from whether a schedule's job runs there in a tenant's store, and refuses there as before (spec 0069 FR-023). A
    handler, a job and a scope a hosted service creates take it as before. What to write instead: a singleton that took
    `ITenantLoop` takes `IServiceScopeFactory`, creates a scope, and resolves the loop there. A scope that code inside a
    schedule's job creates for itself is not that job's run, and its loop is not refused.
  - **A durable object that reaches itself through another scope answers `concurrency.locked` after the lock
    timeout.** The chain of running calls belongs to the scope and ends with the call. A call back to the same object in
    the scope of the call is refused at once, with the message that names both objects, as before. A call back through
    a scope of its own waits for the object as any caller does and answers `concurrency.locked` once the lock timeout
    ends (5 seconds by default), as a call back through an actor already did, where it was refused at once; work a
    method started and does not wait for is served as any caller when it later calls the object through a scope of its
    own, where it was refused for as long as it ran. What to do: an object that has to act again sets its alarm or
    enqueues a job.
  - **After-commit work enqueued too late throws.** The queue the outermost handler of a scope opens belongs to the
    scoped `AfterCommitWork`. For a scope that serves one flow nothing changes: the work runs after the outermost handler
    succeeded, a nested handler that failed has its work discarded, and a handler the work sends runs as the outermost
    of its own run. A task or a timer that a handler started and does not wait for can no longer enqueue once the
    outermost handler returned: `Enqueue` throws, where the work used to join a queue that had already run and was
    lost. `TransactionDecorator`, `IdempotencyDecorator` and `PreviewDecorator` take `afterCommit` (optional, last); a
    decorator composed by hand passes the scope's `AfterCommitWork`, or keeps the work of a run it rolled back.
  - **Nested domain-event publishes are counted per scope.** A publish nested more than 32 deep in one scope still
    throws. A publish from a task a consumer started and does not wait for counts from the top once the publish
    returned, where it counted on from the consumer's depth, and a cycle that creates a new scope at every step is not
    bounded by the limit.
- **Module roles no longer switch the role per statement** (`Elarion.Abstractions`, `Elarion`, `Elarion.AspNetCore`,
  `Elarion.Generators`, `Elarion.Connections`, `Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  `Elarion.EntityFrameworkCore`, ADR-0248, spec 0089) **[BREAKING]** for code written against the unreleased
  module boundaries of ADR-0172. The SQL session, the one-shot sessions and transactions and an EF Core context no
  longer switch the connection's role to the module whose code runs (`SET LOCAL ROLE`, `SET ROLE`, `RESET ROLE`), and
  nothing records which module's code runs: a module contract resolves to the implementation its module registered, a
  module's hosted `[Service]` is registered as itself, so a `BackgroundService` stays one to the host, and the routes a
  module maps in `MapEndpoints` map as they are. The roles, their names, the prefix, the grants and the streams that
  migrate under them stay (see Added). A database migrated by the earlier form keeps its roles; its module roles had
  `INHERIT FALSE`, and the next `db migrate` makes the login inherit them, so run it before the new version serves.

  | Removed | Instead |
  | --- | --- |
  | `EnforceModuleBoundaries()`, `EnforceModuleBoundaries(o => o.RolePrefix = "shop")` | `UseModuleRoles()`, `UseModuleRoles(roles => roles.RolePrefix = "shop")`; `roles.RunAs = "Name"` for a host the database is to refuse |
  | `PostgreSqlModuleBoundaryOptions` | `PostgreSqlModuleRoleOptions`, with `RolePrefix` unchanged |
  | `ModuleCode`, `ModuleCode.Enter(type)`, `ModuleCode.EnterIfTracked(services, type)`, `ModuleCode.Current`, `ModuleCodeTracking` (`Elarion.Abstractions`) | delete the call; nothing replaces it. A test that read `ModuleCode.Current` asserts what the code does |
  | `ISqlSessionRoles` (`Elarion.Sql`) | nothing: a connection keeps the role it opened with |
  | `ModuleCodeDecorator<TRequest, TResponse>`, `StreamModuleCodeDecorator<TRequest, TItem>`, `ModuleCodeAsyncEnumerable<T>` (`Elarion`), the stages the generated pipelines added | nothing |
  | `ModuleHostedService` (`Elarion`) | the service itself |
  | `NodeTimerDescriptor.DeclaringType` (`Elarion.Abstractions`), which a run entered the module's code by | delete it where a test builds a descriptor; the generated registration no longer sets it |
  | `ModuleContractServiceDescriptor` (`Elarion`) and the generated contract forwarder | a plain `ServiceDescriptor` of the contract and its implementation |
  | `ModuleCodeMetadata` (`Elarion.AspNetCore`) | nothing |
  | the log message `ModuleBoundaryLoginSkipsRoles` (`Elarion.Sql.PostgreSql`, event id 1) | nothing |
  | `ELMOD028`, a module that opens a connection past the SQL session | nothing; remove it from `#pragma` lines, `NoWarn` and `.editorconfig` |
  | `ELSG021`, a module contract its forwarder could not implement | nothing; remove its suppressions |
- **A handler is code; an operation is the way in** (`Elarion.Abstractions`, `Elarion`, `Elarion.Generators`,
  `Elarion.Grpc`, `Elarion.AspNetCore`, `Elarion.Actors`, `Elarion.WebDav`, `Elarion.WebPush.AspNetCore`,
  `Elarion.Testing`, ADR-0245, spec 0086) **[BREAKING]**. `[Operation]`, the new name of `[Handler]`, is the one
  declaration that lets a caller reach a handler: on the operation wire, MCP, connections and agents, under a route with
  `[HttpEndpoint]`, through the host's mapping of a stream, and by type through gRPC, a custom transport or an endpoint
  of the host. Only an operation has a permission. A handler without it (a job's, an event consumer, a step a job sends)
  is code the application runs: it needs no attribute, has no permission and has no way in, and the application sends
  it through `IHandlerSender`. Who may call is checked where a caller enters, never when the application sends a
  handler in process; `[RequireResource]`
  holds on every call. A transport is always a caller's entry. Nothing on a wire changes for what was an operation:
  operation names (inferred ones included), URLs, permissions, MCP tool names, the exported schema and the generated
  client stay, and a handler that had only `[HttpEndpoint]`, or a stream handler, keeps its name and permission when it
  gets `[Operation]`. The old names are removed, with no obsolete type standing in for them. `IHandler`,
  `IStreamHandler`, `IHandlerSender`, the handler pipeline, `[HandlerDecorator]`, `[HandlerTelemetry]`,
  `HandlerMetadata` and `StreamHandlerMetadata` keep their names: they are about the code. See
  [On whose behalf the application acts](https://elarion.wimmesberger.dev/docs/concepts/authorization#on-whose-behalf-the-application-acts)
  and [Handlers that are no operation](https://elarion.wimmesberger.dev/docs/concepts/authorization#handlers-that-are-no-operation).

  **What fails the build, and what to write instead:**

  | Before | Now |
  | --- | --- |
  | `[Handler]`, `HandlerAttribute` | `[Operation]`, `OperationAttribute`: the same optional name, inference and `Transports`; read on the class that declares it (`Inherited = false`) |
  | `HandlerTransports` | `OperationTransports`, with the same members and values, and `None` (= 0) for an operation that no transport routing by name carries |
  | `[Handler(Scope = ServiceScope.Singleton)]` | `[Operation, HandlerScope(ServiceScope.Singleton)]`; `[HandlerScope(…)]` alone on a handler that is no operation, under the same checks `ELSG011` to `ELSG013` |
  | `[McpHandler]`, `McpHandlerAttribute` | `[McpTool]`, `McpToolAttribute` |
  | `HandlerDispatcher`, `HandlerRoute` | `OperationDispatcher`, `OperationRoute` |
  | `HandlerClientMetadata` | `OperationClientMetadata` |
  | `IHandlerGate`, `HandlerGates` | `IOperationGate`, `OperationGates` |
  | `HandlerInvoker`, `StreamHandlerInvoker`, `StreamHandlerInvocation<TItem>` | `OperationInvoker`, `StreamOperationInvoker`, `StreamOperationInvocation<TItem>` |
  | `ConnectionHandlerInvoker`, `ConnectionHandlerInvokerOptions` | `ConnectionOperationInvoker`, `ConnectionOperationInvokerOptions` |
  | `GrpcHandlerInvoker`, `GrpcStreamHandlerInvoker` | `GrpcOperationInvoker`, `GrpcStreamOperationInvoker` |
  | `[HttpEndpoint]` on a handler without `[Handler]` | `[Operation]` beside it, else `ELAUTH019`. `[Operation(Transports = OperationTransports.None)]` keeps it off the transports that route by name; any other `Transports` puts the operation on the operation wire too |
  | `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`, `[RequireClaim]`, `[RequirePolicy]`, `[RequireAuthenticated]`, `[AllowAnonymous]`, `[HttpEndpoint]` or `[McpTool]` on a handler without `[Operation]`, carried or inherited: an event consumer, a job's handler, a base class | the error `ELAUTH019`: add `[Operation]` to let callers reach the handler, or remove the attribute. A job that callers may start gets an operation that enqueues it, or `[Operation]` beside `[Job]`. `[RequireResource]` needs neither |
  | `[Operation]` on a handler whose response is not a `Result` (the warning `ELRPC002`) | the error `ELRPC002`: answer a `Result` |
  | `[AllowAnonymous]` beside `[RequireResource]` | the error `ELAUTH020` (see Fixed) |
  | A member of `ElarionPermissions`, an entry of a `[PermissionSet]` or of the TypeScript `Permissions` that names the permission of a handler without `[Operation]` | gone: the handler has no permission (`ELAUTH012` for a set). Delete the reference, or add `[Operation]` if callers should reach the handler; the permission comes back with its name |

  `Transports` says which transports that route by name may carry an operation. An operation that answers
  `ElarionStreamedFile`, and a stream operation, are not carried by them and need no `Transports` to say so; `ELRPC005`
  ("A transport that routes by name cannot carry this operation") is reported only for a `Transports` argument that
  names one. Such an operation, and one with `OperationTransports.None`, is listed in the exported schema's `endpoints`
  block when it has a route, and is in no name-routed surface; `[McpTool]` on one is the warning `ELMCP003`, as on an
  operation whose `Transports` exclude MCP. `[Job]` beside `[Operation]` builds: a caller is checked as at any
  operation, the worker's run is not, and `ELJOB005` reports only `[RequireResource]` and `[Idempotent]` on a job's
  handler. `AuthorizationRequirements.InProcess` and `ElarionTestScope.SendAsApplicationAsync` are new, and the way in
  (`IOperation<,>`, `IOperationSender`, see Added) is a contract of `Elarion.Abstractions`, so a package or a custom
  transport that references the contracts only calls an operation as the framework's transports do.

  **What does not fail the build, and what to do.** These change what runs; check each against the application.

  - **A handler without `[Operation]` has no way in.** Reached from gRPC by type, a custom transport or a typed
    connection call, it throws, naming the way in that was looked for; a route by name to it stops the host at start;
    `IOperationSender` and a test that sends it with `SendAsync` throw an `InvalidOperationException` that names the
    request, `[Operation]` and `IHandlerSender`. A stream handler the host maps without `[Operation]` throws before its
    stream starts. Sent by the application through `IHandlerSender`, from any code, it runs. An endpoint of the host
    that injects the handler or sends it with `IHandlerSender` serves its caller unchecked, and the build warns
    (`ELAUTH021`). What to do: put `[Operation]` on what a caller reaches (`Transports = OperationTransports.None`
    keeps it off the transports that route by name), which gives it the permission it had, so grants keep working;
    in a route written by hand, send through `IOperationSender`; in a test, send with `scope.SendAsApplicationAsync`,
    or enqueue the job and run it with `host.Jobs.RunDueAsync()`.
  - **A CalDAV or CardDAV source handler and a Web Push handler need `[Operation]`.** The DAV sources and the
    `MapElarionWebPush()` endpoints serve a caller over HTTP, as a transport does. A source handler without
    `[Operation(Transports = OperationTransports.None)]` builds, and the host refuses to start, naming the handler, its
    source and the attribute; a Web Push handler without `[Operation]` makes `MapElarionWebPush()` throw the same way.
    One that declares `[RequirePermission]` without `[Operation]` fails the build with `ELAUTH019`. A handler registered
    by hand, outside the generated registration, has no way in and is refused the same way. What to do: add the
    attribute.
  - **A handler without `[Operation]` has no permission.** Its permission leaves the catalog, the manifest, the grants
    file, the exported schema and the TypeScript `Permissions`. A grant that names it as text (`Grant(role, "…")`, a
    permission claim an identity provider issues, the scope of an API token) grants nothing and is not reported; a grant
    snapshot test names what each role lost. What to do: delete those grants, or add `[Operation]` where a caller should
    reach the handler.
  - **A requirement an operation declares no longer protects it on an in-process call.** A handler sent through
    `IHandlerSender`, a module contract or an injected handler (what an admitted operation, a job, a schedule, an event
    consumer, a workflow step, a node timer, a durable object, an actor or any other application code sends in process)
    evaluates none of the operation permission, `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`,
    `[RequireClaim]`, `[RequirePolicy]` and `[RequireAuthenticated]`, nor the global rules (`IGlobalAuthorizationRule`,
    which now run once for a call that enters) or the permission ceiling. Only `[RequireResource]` is, against the user
    of the scope, answering `unauthorized` in a scope without one. An `IAuthorizer` of the host's own is given those
    resource rules alone, marked `AuthorizationRequirements.InProcess`, and is not asked for a handler without one. A
    caller who enters through the way in is checked as before. This fails open, and no analyzer sees it in process.
    What to do: put a requirement meant to stop the callers of an outer operation on that operation, or check in the
    handler with `ICurrentUser` or `IPermissionChecker` (which the ceiling still cuts); make a policy that decides by
    the record a `[RequireResource]` rule or a check in the handler; move a global rule that must also hold for work
    the application starts by itself into that handler or the code that starts the work.
  - **A stream operation checks its caller once, at its start.** A transport starts it through its way in; what its
    handler sends in process, at its start and at every step, was checked against its caller and is not any more, by
    the rule above. What to do: as above.
  - **A dispatch through a transport is checked as a caller's, wherever it is made.** The dispatch by name
    (`OperationDispatcher`: the operation wire, JSON-RPC, MCP, a connection, an agent's tool call), the operation gates,
    `OperationInvoker`, `StreamOperationInvoker`, the gRPC and connection invokers, the generated HTTP routes,
    `ElarionHttpResults.ToStreamResult`, the session endpoint, the Web Push endpoints and the CalDAV and CardDAV sources
    resolve the operation's way in, so application code that dispatches through them is checked against the user of
    the scope, and refused in a job or a consumer, which has none. What to do: send the handler with `IHandlerSender`;
    a custom transport resolves `IOperation<,>` or sends through `IOperationSender`.
  - **What an event consumer and an actor send is the application's.** What a `[ConsumeEvent]` method sends in process
    through `IHandlerSender` was refused for want of a user, unless the event was published inside an admitted
    operation; it now runs, as a handler-form consumer's sends do. What an actor's turn sends in process is not checked
    against whoever activated the actor. What to do: nothing, unless code relied on that check; then check in the
    handler.
  - **After-commit work is the application's.** A handler that work enqueued on `IAfterCommit` sends through
    `IHandlerSender` runs, one that is no operation included, and an operation it sends that way is not checked against
    the request's caller any more, by the rule above. A dispatch by name or `OperationInvoker` from the work is still a
    caller's. What to do: nothing, unless the work relied on the caller's check; then check in the handler it sends.
  - **A streamed file's content is the application's.** The writer of `ElarionStreamedFile.FromWriter` and the open of
    `ElarionStreamedFile.Deferred` run after the handler returned; a handler without `[Operation]` that they send
    through `IHandlerSender` runs, and an operation sent that way is not checked against the caller. The writers of
    `SpreadsheetWorkbook`, `CalendarWriter` and `ContactWriter` that answer a streamed file are writers of the same
    kind. What to do: nothing, unless the writer relied on the caller's check; then check in the handler it sends.
  - **Application code the framework runs by itself is the application's.** What the flush of a `WriteBehindBuffer`,
    the publish of a `KeyedConflater`, the write of a `StagedBatchFlusher`, an `IClientEventSubscriptionObserver`, an
    `IClientConnectionObserver`, an `IClientSnapshotContributor`, an `ISeedData`, an `ICodeMigration` and an
    `IRequiredData` send through `IHandlerSender` runs, whoever created the buffer, subscribed, connected or started the
    run, so a seed that sends a handler without `[Operation]`, as its documentation says, runs. The timers and loops
    these helpers start no longer take on their creator's execution context. What to do: nothing, unless such code
    relied on a caller's check; then check in the handler it sends. An `IResourceAuthorizer`, an
    `IAuthorizationPolicy`, a global rule and a decorator in the `Outer` slot still run before the caller is admitted;
    what they send through `IHandlerSender` is the application's too.
  - **`Transports = 0` means no transport.** `(HandlerTransports)0` was mapped on the operation wire, while the JSON
    check took it for in-process only; `OperationTransports.None` is on none of the transports that route by name, and
    is reached by its route and by type only. What to do: name the transports the operation is meant for.
- **The events client reads its stream with `fetch`** (`@swimmesberger/elarion-client-generator`, `Elarion.AspNetCore`,
  ADR-0244) **[BREAKING]**, so it can send a bearer token: `createElarionEvents({ url, headers, credentials, fetch })`; `headers`
  as a function is read on every connect. It reconnects after a stream that ends, fails or is refused, with a backoff,
  and sends `Last-Event-ID`; the wire is unchanged. The server ends a stream when the sign-in that opened it expires (at
  least a minute after it opened), and the client reconnects with its current credential. What users must do: replace
  the option `eventSource` with `headers`, `credentials` or `fetch`.
- **Session renewal covers the event stream through `session.fetch`** (`@swimmesberger/elarion-pwa`) **[BREAKING]**:
  `session.eventSource`, the options `createEventSource` and `probeIntervalMs`, `SessionEventSource` and
  `DEFAULT_SESSION_PROBE_INTERVAL_MS` are removed. What users must do: pass `fetch: session.fetch` to
  `createElarionEvents`.
- **The shell takes its client events one way** (`@swimmesberger/elarion-ui-headless`) **[BREAKING]**: `createShell({
  events })` accepts the result of `createElarionEvents(…)` as it is or its `$client` (`ClientEvents`,
  `clientEventSource`), and so does `useList`'s `events`; `ShellTransport.eventsUrl`, which nothing read, is removed.
  What users must do: delete `eventsUrl` from the transport and pass the events client as `events`.
- **The build describes a job's saved state** (`Elarion.Generators`): the type of every `IJobContext.SaveAsync<T>` and
  `LoadAsync<T>` in a module joins the module's JSON metadata, so no `JsonSerializerContext` is written for it. A `T`
  that is a type parameter is `ELJOB014`; a shape the generator leaves to a context is `ELRPC016` at the call.
- **`host.Jobs.RunDueAsync()` runs due jobs in the order the claim takes them** (`Elarion`, `Elarion.Testing`):
  the queue of the highest priority first, then the due time, so a test of priority needs no real worker.
- **A cron time that a clock change skips now runs at the end of the gap** (`Elarion.Abstractions`, spec 0069
  FR-011). `CronExpression.GetNextOccurrence` used to drop a local time that does not exist on the night the clock goes
  forward, so a schedule of `Cron = "0 30 2 * * *"` in `Europe/Vienna` did not run that day. It now runs at
  the first valid instant after the gap, 03:00 in that example; several skipped times lead to one run. An expression
  whose hour field names every hour still skips such times, since the hours after the gap have times of their own. A
  local time that the clock repeats occurs once, as before. `[Schedule]` reads it.
- **BREAKING: `IBlobStore.OpenReadAsync` takes the part to open** (`Elarion.Blobs`, ADR-0257, spec 0096). Code that calls
  `OpenReadAsync(blobRef, ct)` compiles unchanged: it is now an extension method that opens the whole blob. A store of
  your own, or a test double, implements `OpenReadAsync(BlobRef, BlobReadOptions, CancellationToken)`: settle the part
  with `options.Within(size)`, open only those bytes, and pass the range to the new constructor of `BlobDownload`. A
  mocking library must set up that method, not the extension.
- **BREAKING: a blob store or staged-upload store of your own has more to do** (`Elarion.Blobs`, ADR-0258, spec 0097). Code
  that only calls the stores compiles unchanged. An `IBlobStore` must implement `CopyAsync` and `MoveAsync`, and must call
  `BlobDigestMismatchException.ThrowIfMismatch(request.ExpectedContentSha256, hash)` before it makes content visible; the
  compiler does not remind you of the second. An `IStagedUploadStore` gets the place from
  `completion.PlaceFor(container, name)`, since `StagedUploadCreation.Container` and `Name` may be `null`, stores the blob
  in `completion.BlobState`, and calls `completion.EnsureRepeats(…)` when the upload is already complete.
- **`HEAD` answers on every `[HttpEndpoint]` `GET` handler that returns `ElarionStreamedFile`, and on the blob download
  endpoint** (`Elarion.Generators`, `Elarion.AspNetCore.OpenApi`, `Elarion.Blobs.AspNetCore`, ADR-0257). It was a `405`.
  The handler runs with all its checks, and no content is sent; a ranged file does not even open it. If you mapped
  `HEAD` on such a route yourself, remove that endpoint: the two are ambiguous. The document of `AddElarionOpenApi`
  describes the `GET` alone; a plain `AddOpenApi` shows both.
- **BREAKING: the PostgreSQL blob store keeps content in rows of a fixed size, so a blob may be larger than 1 GiB and
  the database server holds about one row per read or write** (`Elarion.Blobs.PostgreSql`, ADR-0254, spec 0095).
  **Stop every node of the release before, then start this one.** The migration changes the tables, and the two releases
  cannot share a database: an old node that is still up fails on every blob read, save and append with an error about
  the missing column `data`. Content was one `bytea` value per blob. PostgreSQL refuses a value over 1 GiB, and the
  server held about four times the blob to write it and twice to read it. A staged upload's every append rewrote all the
  bytes before it: 64 MiB in 1 MiB chunks took 37 s and 3.1 GiB of WAL. Now `blob_contents` holds rows of at most
  `PostgreSqlBlobStoreOptions.ContentRowSize` bytes (1 MiB by default, `AddElarionPostgreSqlBlobStore(options => …)`),
  keyed by byte offset. A save streams any source without buffering, with or without a `ContentLength`; a non-seekable
  source that does not match the length it declares still fails. A save or a completed upload that fails inside your unit
  of work now takes back only itself, so the blob stored before stays, also when you catch the error and commit. A read
  inside a unit of work no longer buffers the blob: it goes on after the commit and fails with an `IOException` if the
  blob changes under it. A download closed early no longer reads the rest of the blob first. Staged uploads keep their
  bytes as rows of the same table. An append inserts rows under the offset guard and commits each one, and completion
  hands the rows to the blob without copying them. Measured with 1 MiB rows, the server process stayed at about 35 MiB
  to save or read blobs up to 768 MiB. 256 MiB of staged appends wrote 274 MiB of WAL, their completion 122 KiB. The
  migration (version 2 of `Elarion.Blobs`) keeps stored content where it is, as one row per blob, without copying it,
  and renames `blob_contents.data` to `content`; it also runs on tables an EF Core model created and on tables a
  publication publishes. An old blob is read in pieces too, unless PostgreSQL had stored it compressed; then it is read
  whole until it is saved again. Version 2 of `Elarion.Blobs.StagedUploads` moves the bytes of uploads in progress into
  rows and drops `staged_uploads.data`; that stream now runs after `Elarion.Blobs`. This change leaves the interfaces as
  they are. SQL of your own that reads `blob_contents` must read the rows of a blob in `byte_offset` order.
  See [Content I/O](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#content-io).
- **BREAKING: an app password has an owner that is a person or a service account** (`Elarion.AppPasswords`, `Elarion.AppPasswords.AspNetCore`, ADR-0256, spec 0094). Calls of `IAppPasswords` with
  a user id and rows copied into `elarion_app_passwords` keep working. What changes: an implementation of
  `IAppPasswords` or `IAppPasswordStore` implements the members with `AppPasswordOwner`, `ReplaceAsync`, `FindAsync`,
  `ListAllAsync` and those for a holder (`RemoveHeldAsync` in a store, which also counts app passwords with a holder apart),
  and `AddAsync` instead of `TryAddAsync`; `AppPasswordCredentialContext.RequiredKind` is
  `Accepts(scope)`, because a scheme no longer accepts one kind; the contexts' `Options` is `AppPasswordSchemeOptions`, the
  base of both schemes' options; `AppPasswordScopeKind.Other` is `Application`. `Elarion.AppPasswords` now
  references `Npgsql`, and `Elarion.AppPasswords.AspNetCore` references `Elarion`. Run the migration plan before the new
  version serves requests, as for every store.
- **BREAKING: the bulk verbs are one package with nothing to register, and the upsert is a verb of its own**
  (`Elarion.EntityFrameworkCore.BulkOperations`, ADR-0249, spec 0090). `ExecuteInsertAsync` and the new
  `ExecuteUpsertAsync` on `DbSet<T>` run on any EF Core context on the Npgsql provider, with no registration; the
  package references only `Npgsql.EntityFrameworkCore.PostgreSQL`, so an application uses it without the rest of
  Elarion. An upsert is said in one builder with EF Core's planned words: `u => u.Match(key)`, `SetProperties`,
  `SetAllExcept`, `SetProperty` with a constant or `(stored, incoming) => value`, `Where((stored, incoming) => …)` and
  `DoNothing()`. `ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` write the stored primary key and the
  database-generated values into the given instances, matched by key or, for a key the database generates, by a source
  ordinal through `MERGE … RETURNING` (PostgreSQL 17; refused by name on 16). Every call is all or nothing, with or
  without a transaction of the context's; a table under row-level security can be written and its policy checks every
  row; every statement but a binary `COPY` is a command of the context, so command interceptors and logging see it; the
  context's command timeout bounds it. A list of up to 1,000 rows (more, up to a measured limit) is one statement and
  creates no table; a small upsert takes about half the time it did. To move: drop
  `UseElarionPostgreSqlBulkOperations()` and the `Elarion.BulkOperations.PostgreSql` reference; write
  `ExecuteInsertAsync(rows, new BulkInsertOptions { OnConflict = BulkInsertConflictBehavior.Update }, ct)` as
  `ExecuteUpsertAsync(rows, ct)`, `ConflictProperties = [nameof(Counter.Key)]` as `u => u.Match(c => c.Key)`,
  `OnConflict = BulkInsertConflictBehavior.DoNothing` as `u => u.DoNothing()` (with `Match` when the key was not the
  primary key), and raise a long import's timeout with `Database.SetCommandTimeout`. Two behaviors change: an update
  never assigns the primary key, so a row matched on another unique index keeps its own; and `DoNothing()` skips a row
  that conflicts on the match key only, where it skipped a conflict on any unique constraint, so another conflict is
  now an error.
- **`Elarion.EntityFrameworkCore` references `Microsoft.EntityFrameworkCore.Relational`** (ADR-0122). `JsonMember`'s
  translation is relational; every relational provider brings the package anyway.
- **BREAKING: one build-time export writes the schema and the OpenAPI documents** (`Elarion.AspNetCore.SchemaGeneration`,
  `Elarion.AspNetCore.OpenApi`, `Elarion.AspNetCore`, `Elarion`, `Elarion.Schema`, ADR-0236, spec 0080). A build wrote
  `rpc-schema.json` with Elarion's export, which starts the host without its hosted services, and the OpenAPI document
  with Microsoft's, which starts it again and runs every hosted service, the migration plan included. Startup work was
  guarded by `OperationSchemaGeneration.IsRunning`, which recognized Elarion's export only. Now `ElarionGenerateSchema`
  writes each OpenAPI document as well, the default document and one per HTTP API, at `openapi/{name}.json` below the
  new `ElarionDocumentsOutputDirectory` (default `obj/`), from the same inert start of the host. The OpenAPI package
  hands its documents to the export through `IBuildTimeDocument` (`Elarion.AspNetCore`), so the export references no
  OpenAPI package. `BuildTimeExport.IsRunning` (`Elarion.Hosting`, package `Elarion`) replaces
  `OperationSchemaGeneration` and is true under Elarion's export and under Microsoft's (`GetDocument.Insider`); its
  environment variable is `ELARION_BUILD_EXPORT`. A project with both exporters on gets the warning `ELARIONRPCGEN001`.
  What to do: replace `OperationSchemaGeneration.IsRunning` with `BuildTimeExport.IsRunning`; to export OpenAPI with
  Elarion, remove `OpenApiGenerateDocuments` and `Microsoft.Extensions.ApiDescription.Server`, set
  `ElarionGenerateSchema`, and read the documents from `openapi/{name}.json` instead of `{ProjectName}.json`.
- **The OpenAPI document carries each operation's declared errors** (`Elarion.AspNetCore`, `Elarion.AspNetCore.OpenApi`,
  `Elarion.Generators`, ADR-0235, spec 0079). A route of the operation wire or of a generated `[HttpEndpoint]` lists the
  problem statuses its handler's error contract maps to, plus `400` and `500`, instead of the same seven on every route,
  and each status is described by its codes: a `const` `code` with its typed `data`, a `oneOf` when several codes share
  the status, and `x-elarion-decision` on a decision. A client generated from the document branches on `error.code`
  and reads `error.data` without a cast or a payload schema of its own. A route mapped by hand keeps
  `ProducesElarionErrors()` and its fixed list; `ProducesElarionErrors(errors)` and `ElarionErrorContractMetadata` are
  new. A client generated from the document no longer sees statuses a route cannot answer, such as `404` on a query
  that declares no `NotFound`. Rebuild an assembly with `[HttpEndpoint]` handlers to get the contract on its routes; one
  built before keeps the fixed list.
- **BREAKING: MCP serves the operations the host chooses** (`Elarion.AspNetCore.Mcp`, `Elarion.JsonRpc`,
  `Elarion.Agents`, `Elarion.Generators`, ADR-0234, spec 0077). A host that referenced `Elarion.AspNetCore.Mcp` served
  every operation whose `Transports` include MCP, which is every operation by default, so a new module or a new version
  of a packaged module added tools without a line changing in the host. The MCP server now lists and runs only the
  operations the host chooses with the tool selection agents have: `UseMcp(mcp => mcp.Module("Billing").Tag("assistant")
  .Operations("clients.search").Except("invoices.purge"))`. An operation not chosen is neither listed nor callable.
  `OperationTransports.Mcp` keeps its value and says only that an operation may be a tool; the default of `Transports`
  stays `All`. A host that serves MCP without a selection fails its start with a message that names `UseMcp`, and so
  does a selection, of MCP or of an agent, that names a module, client tag or operation the composition does not
  declare (a module switched off by configuration counts as declared) or chooses by name an operation whose transports
  exclude its surface. `AgentToolSelection` is now `ToolSelection` in `Elarion.JsonRpc.Mcp`, and the tool metadata
  carries each operation's module and client tag keys. What to do: add `mcp.Module("…")` to `UseMcp` for each module
  whose operations the host served on MCP, or `AddElarionMcp(…, o => o.Module("…"))` in a host composed by hand.
- **BREAKING (for a class that implements `IAppPasswords`): `IAppPasswords` has a `CreateAsync` overload with
  `AppPasswordCreateOptions`** (`Elarion.AppPasswords`, spec 0081). The overload without options now forwards to it as
  a default interface member, so callers are unchanged. What to do: a class of the application's own that implements
  `IAppPasswords`, a test double for example, implements the new overload instead of the old one. A custom
  `IAppPasswordStore` should remove the user's passwords that expired at or before the record's `CreatedAt` in
  `TryAddAsync`; one that does not counts them toward the cap, which refuses sooner, never later. The registered
  `IPermissionChecker` is now the ceiling checker over `ClaimsPermissionChecker`, which stays resolvable as itself.
- **BREAKING: secret settings refuse a key ring that is not persisted, or rests in the clear outside the file system**
  (`Elarion.Settings.DataProtection`, ADR-0230). Outside Development, a host that protects its settings with
  `AddElarionSettingsDataProtection` no longer starts when its Data Protection key ring has no repository, or has one
  that is not the file system and no key encryptor: the checks protected columns make (ADR-0206, ADR-0227). Until now
  such a host started, lost its secrets with the machine in the first case and kept the keys beside the secrets they
  open in the second. What to do: call `PersistKeysToFileSystem(…)` or another `PersistKeysTo…`, and for a key ring in
  a database, a cache or a blob store also `ProtectKeysWithCertificate(…)` or another `ProtectKeysWith…`. Keys written
  before the encryptor was set stay in the clear: make a new key, protect the secrets again with
  `ISettingReprotector`, and remove the old keys. There is no switch; a host with an `ISettingValueProtector` of its
  own is not checked.
- **BREAKING: an offset page reports the page and the page size it was read with** (`Elarion.Abstractions`,
  `Elarion.EntityFrameworkCore`, `Elarion.Sql`, `@swimmesberger/elarion-ui-headless`, spec 0078). `OffsetPage<T>` has
  two more required members, `Page` and `Size`: the page number and the page size the server used, after clamping a
  size to the handler's maximum and replacing a size or page below 1. A client counts pages as `ceil(total / size)`
  from the answer instead of mirroring the handler's maximum; the generated client types both as `number`, and the
  headless list counts its pages by them. `ToOffsetPageAsync` and `QueryOffsetPageAsync` fill them; code that builds an
  `OffsetPage<T>` itself sets both. `OffsetPage<T>.Empty` is gone, since it could not know a size: build the empty
  page with the request's page and size, or let the paging call answer it.
- **BREAKING: an in-memory integration event published outside a transaction is delivered at once**
  (`Elarion`, ADR-0223). This is what the outbox does when it writes its row at once. Until now such an event waited for the next
  autocommitted `SaveChanges` of an EF Core context and was dropped if the save failed or never came. Publish inside a
  unit of work (a command, by default) to deliver an event with its writes or not at all. New
  `AddElarionInMemoryEventBus()` overloads register both planes without naming a context.
- **BREAKING: the SQL tier's permission gates decide by the host's grants** (`Elarion.Abstractions`, `Elarion`,
  `Elarion.EntityFrameworkCore.Generators`, ADR-0217, spec 0064 FR-013 and
  FR-014). `QueryAuthorizers.WhenPermission` and `[ResourceFilter].BypassPermission` read only the permission claim, so
  a role granted a permission by `Grant(role, …)` was refused by the filter that the gate let call. They now ask the new
  `ICurrentUser.HoldsPermission`, which the default current user answers by the grants, permission sets expanded, and
  the permission claims, as the default checker does. Their inverse, and `IPrincipalDirectory.HoldersOf`, list the
  members of the roles the grants give the permission to besides the claim holders, and every principal when every
  authenticated caller is granted it (`HoldersOf` then throws). What to change: `IPrincipalDirectory<TKey>` has a new
  member, `Grants`; a directory of your own returns the registered `IPermissionGrants` (inject it). `WhenPermission`'s `claimType` parameter, `HoldersOf`'s `claimType` parameter and
  `[ResourceFilter].PermissionClaimType` are removed: the claim type is the host's `AuthorizationOptions.PermissionClaimType`.
  An `ICurrentUser` of your own that is not `ClaimsPrincipalCurrentUser` holds a caller to the permission claims only,
  unless it implements `HoldsPermission`.
- **A body over the server's own limit is a `413` problem** on `[HttpEndpoint]` routes and the operation wire
  (`Elarion.AspNetCore`, spec 0066), with the code `request.too_large` and the limit in `data.maxBytes`; before, the
  server's `BadHttpRequestException` left the endpoint without problem details.
- **BREAKING: the pipeline carries the handler's own result, and a declared error is a partial type**
  (`Elarion.Abstractions`, `Elarion`, ADR-0210, spec 0038). The pipeline of a handler that returns
  `Result<T, TError1, …>` was built over `Result<T>`: its innermost stage turned a declared error into an `AppError`,
  and a caller in process got the case back through a second conversion. The pipeline is now built over the handler's
  result, so a declared error passes through every stage as itself and allocates nothing on the way; the transports
  resolve `IHandler<TRequest, Result<T>>` as before, behind one adapter. What an application changes:
  - Every type marked `[DeclaredError]` needs the `partial` modifier, and so does each type that contains it
    (`ELRPC031`). `Elarion.Abstractions` now bundles a generator that writes the code and the kind into the type as
    static members (`IDeclaredError<TSelf>`), in a contract assembly as in any other; each `TError` of a result is
    constrained to that interface. `ELRPC020` (an invalid code, the kind `DecisionRequired`) is reported where the
    error is declared. A declared error that is a class must be `sealed` (`ELRPC033`): a derived error passed as its
    base would be read as the base's case.
  - A `switch` expression that misses a case no longer builds: the `Elarion` package adds the compiler's `CS8509` to
    `WarningsAsErrors`, for every switch expression of an assembly that has the package in its graph, over an
    enumeration as much as over a result. Add the missing arm, or add `CS8509` to `WarningsNotAsErrors` to get the
    warning back. A `switch` statement over a result that leaves a case unhandled is the new error `ELRPC032`. A
    catch-all (`default`, `_`, `var`) handles the remaining cases unless it can only throw; one that throws is
    reported with the cases it hides, in a statement and in an expression (`_ => throw …`). After a statement whose
    sections all return, throw behind the `switch`.
  - A handler is registered under the result it returns, and under `Result<T>`. Code that names
    `IHandler<TRequest, X>` with other declared errors than the handler's compiled before and failed when it was
    resolved; it is now the error `ELRPC034`, which is how a caller that injects a handler directly learns that the
    handler gained or lost a declared error.
  - An application decorator (`[HandlerDecorator]`) around a handler with declared errors is closed over the handler's
    result, not over `Result<T>`. One written over `TResponse : IResultError` needs no change. One that tests
    `response is Result<Order>` in its body still compiles, and the test is false for such a handler: write it over
    `IValueResult<TResponse, Order>`, the new interface with `Value`, `Success(value)` and `Failure(error)` that
    `Result<T>` and every `Result<T, TError…>` implement.
  - `VisibilityDecorator` and `PreviewDecorator` take the response as a third type argument
    (`VisibilityDecorator<TRequest, TResponse, TValue>`); `ErrorUnionCaller` is removed and `ErrorUnionHandler` takes
    no conversion delegate. Generated code names them, so only code that constructs them by hand changes.
  - An `AppError` that is exactly what a declared error is described as (the error as `Data`, with its code, kind and
    message) is that case when it enters a result with declared errors, also when the handler returns it itself. An
    error whose kind or message was changed stays an `AppError`.
- **Upload `Location` headers and the cross-origin protection follow the public base URL** (`Elarion.Blobs.AspNetCore`,
  `Elarion.AspNetCore`, spec 0054). The tus endpoints start their `Location` header with `IPublicBaseUrl` when the host
  knows one, and build it from the request as before when it does not. The cross-origin protection treats the public
  base URL's origin as the request's own, so a host behind a proxy without forwarded headers that sets `PublicBaseUrl`
  no longer needs to repeat its origin in `AllowedOrigins` for browsers without Fetch Metadata.
- **BREAKING: a declared query answers a `SqlQuery<T>` that its caller runs** (`Elarion.Sql`, ADR-0194, spec 0043).
  Preview versions gave the `[SqlQuery]` method the session first and a `CancellationToken` last, so the declaration said
  how the query runs. It takes the query's values alone now, and calling it sends nothing: `db.RunAsync(query, ct)` runs
  it, `batch.Add(query)` adds it to a statement batch. Change
  `static partial Task<List<Order>> OfCustomerAsync(ISqlStatementSession db, Guid id, CancellationToken ct)` to
  `static partial SqlQuery<List<Order>> OfCustomer(Guid id)`, `Task` without a result to `SqlQuery`, and the call
  `OfCustomerAsync(db, id, ct)` to `db.RunAsync(OfCustomer(id), ct)`. The old form is the build error `ELSQL070`, which
  names the new one, and a call that is not run is the warning `ELSQL079`. No database change.
- **BREAKING: what a declared query answers follows what its statement returns** (`Elarion.Sql`, ADR-0197,
  spec 0047). Three methods that built before answer differently or fail the build. An `int` over a statement with
  `RETURNING` answers the value returned, not the rows changed: count the rows in the SQL, or answer `List<T>`.
  A `[SqlRecord]` answered without `?` throws `InvalidOperationException` when no row matches, where it answered
  `null`: write `SqlQuery<T?>`. `ELSQL074` widens from an `int` over a `SELECT` to any answer the statement cannot give,
  such as a `long` over an `UPDATE` without `RETURNING`: answer `int`, add `RETURNING`, or answer `SqlQuery`.
- **BREAKING: one value is read with `QueryValueAsync<T>`, `QueryValueOrDefaultAsync<T>` and `QueryValuesAsync<T>`;
  `ExecuteScalarAsync<T>` is removed** (`Elarion.Sql`, ADR-0198, spec 0048). `ExecuteScalarAsync<T>` answered
  `default` whenever the provider's value was not already a `T`: `ExecuteScalarAsync<int>` over a PostgreSQL `count(*)`
  answered 0, on SQLite an `int`, `DateOnly` or `Guid` was always `default`, a typed id or an enum stored by name never
  read, and extra rows and columns were ignored. The three methods read a column as a SQL record's property of the
  type reads it (converters, enum storage, the provider's typed read) and throw on a value of another
  type, naming both. `QueryValueAsync<T>` reads exactly one row of one column and throws on NULL unless `T` is a
  nullable value type; `QueryValueOrDefaultAsync<T>` answers `default` for no row or NULL; `QueryValuesAsync<T>`
  reads every row. Replace a count or an aggregate with `QueryValueAsync<long>` (`long?` when it may be NULL), a lookup
  that may find nothing with `QueryValueOrDefaultAsync<T>`, and read a column as the type it holds: on PostgreSQL an
  `integer` reads as `int` and a `bigint` as `long`. `SqlValueConversions.Register<T>` takes the read as a third
  argument, and a value type registers with `RegisterValue<T>`; generated code calls them.
- **An integration event nobody consumes is published to no one** (`Elarion.Messaging.Outbox`, ADR-0195). The outbox
  failed the publishing command with `InvalidOperationException` when the application registered no consumer of the
  event's type, so a packaged module that announces an event broke every application that does not react to it, its
  own reference host included. The command now goes on. An application that relied on the exception to find a missing consumer finds it in that consumer's
  tests.
- **The SQL tier sends its commands to PostgreSQL with positional parameters** (`Elarion.Sql`). Npgsql parses and
  rewrites a text with named parameters on every execution, and sends one whose parameters are all unnamed as written:
  an interpolated statement the tier runs is now bound as `$1`, `$2` from its own numbering, and every other text the
  tier executes is rewritten from `@name` to `$n` once and the result kept. The generated binders add their parameters
  in the order of their placeholders, so a command is only unnamed, never reordered. 0.1 to 0.4 KB less per statement: a read by key allocates 1.50 KB instead of 1.69 KB, a versioned update
  2.08 KB instead of 2.52 KB (the key statement benchmark). The texts stay named in the generated constants,
  `SqlStatement.Text` and what an `ISqlCommandListener` observes; Npgsql's own command log shows the `$n` it sends. A
  command that cannot be numbered exactly stays named, and commands an application executes itself are untouched
  (ADR-0193).
- **A generated binder declares the type of a null** (the SQL mapper generator). Npgsql matches a prepared statement by
  the types of its parameters and sends an untyped null as of no type, so a statement prepared for a value ran
  unprepared whenever a nullable column was null, and the other way round. A null of a `Guid?`, `string?`, integer,
  `bool?`, `decimal?`, `double?`, `float?`, `DateTimeOffset?`, `DateOnly?`, `TimeOnly?` or `byte[]?` column (and of an
  enum or converted value stored as one) now carries its `DbType`; a `DateTime?`, whose PostgreSQL type depends on its
  kind, stays untyped (ADR-0193).
- **PostgreSQL prepares the statements a connection runs often** (`Elarion.Sql.PostgreSql`). `AddElarionPostgreSql`
  now sets Npgsql's `Max Auto Prepare=64` unless the connection string sets `Max Auto Prepare`: once a connection ran a
  statement five times, the server skips parsing and planning it. Behind a pooler in transaction mode that cannot keep
  prepared statements (PgBouncer before 1.21, or `max_prepared_statements = 0`), add `Max Auto Prepare=0` to the
  connection string. A data source the host builds itself keeps its own setting.
- **The SQL tier reads its own statements by position, and names SQLite parameters with their `@`** (`Elarion.Sql`,
  the SQL mapper generator). A key statement or an insert read its row back through `GetOrdinal` by name, for which
  Microsoft.Data.Sqlite builds a dictionary of the column names per result; the generated statements list the
  record's columns in declaration order, so the new `ISqlRowMapper<T>.ReadInColumnOrder` reads them by position (a
  hand-written mapper keeps reading by name through the interface's default). And Microsoft.Data.Sqlite looks a bare
  parameter name up as written before it tries `@name`, allocating a string and its UTF-8 bytes per parameter on
  every execution: the generated binders and `SqlStatement` now name parameters `@name` on a SQLite command. Npgsql
  strips a prefix, which allocates, so a PostgreSQL command keeps the bare names. On SQLite, per request of the
  end-to-end web benchmark's application: 0.9 KB less for a read by key, 1.9 KB less for an insert, 3.0 KB less for
  a versioned update.
- **A traced request allocates about 2 KB less** (`Elarion`). Two per-request costs found by profiling the end-to-end
  web benchmark's idiomatic application. The `elarion.handler.pipeline` span tag was rendered again for every
  request: its cache sat on the observability decorator, which is built anew for each request; it is now rendered
  once per handler. And the claims-based current user built a lookup of every claim the first time a claim was read,
  which the user enricher does on every traced request, and resolved roles through `FindAll` and LINQ; both now scan
  the principal's claims. Claim checks keep their semantics (ordinal claim types and values, the claims of every
  identity, distinct non-blank roles). Per request of that application: 1.7 KB less for a read by key, 2.1 KB less
  for an insert or a versioned update, 1.9 KB less for a page of 20 rows.
- **Npgsql's statement log follows the environment** (`Elarion.Sql.PostgreSql`). Npgsql logs every statement at
  `Information`, and `UsePostgreSql` hands it the host's logger factory, so a host left at the default level wrote a
  line per statement in production unless its `appsettings.json` lowered `Npgsql`. The registration now sets a default
  for the `Npgsql` category: `Information` in Development, where the statements are as useful as EF Core's command log,
  and `Warning` elsewhere. A level the application names for `Npgsql`, in configuration or with `AddFilter`, still wins;
  a host that passes in its own `NpgsqlDataSource` gets no default. To keep the statements outside Development, set
  `Logging:LogLevel:Npgsql` to `Information`. See
  [Logging](https://elarion.wimmesberger.dev/docs/capabilities/hosting#logging).
- **A request member's initializer is a default, also when it equals the CLR default** (`Elarion`, `Elarion.Schema`,
  ADR-0184). `bool StartRaising { get; set; } = false` and `Condition Condition { get; set; } = Condition.Strong` (the
  enum's first member) were exported as required, because an initializer equal to the CLR default is invisible on a
  constructed instance. Elarion's generated JSON metadata now lists the members declared with an initializer
  (`IJsonMemberInitializers`), and the schema export reads it first, so such members are optional to send and generated
  clients may leave them out. `= null`, `= default` and `= default(T)` state no value and keep the member required. A
  request described by a hand-written `JsonSerializerContext` keeps the instance probe and its limit. Regenerate
  `rpc-schema.json` and the client. See
  [Requiredness](https://elarion.wimmesberger.dev/docs/capabilities/transports/schema-generation#requiredness).
- **Shared JSON metadata describes what is shared, not every public type** (`Elarion`, ADR-0187). In an assembly
  marked `[assembly: SharedJsonMetadata]` that also declares modules, `ElarionSharedJsonMetadata` now describes the
  types under no module that those modules' contracts reach, public or internal, computed in the same build; before, it
  described every public type under no module, EF Core entities, `IEntityTypeConfiguration<T>` classes and services
  included, so marking an application assembly grew its generated code. A library without modules keeps the rule for
  public types, but a type that holds no public property (and declares no derived types), a generated type, and a type
  that implements a `Microsoft` interface (`IEntityTypeConfiguration<T>`, `IHostedService`) are no longer roots. A
  module that reached such a type describes it itself, as it did without the attribute. See
  [Shared-kernel types](https://elarion.wimmesberger.dev/docs/capabilities/serialization#shared-kernel-types).
- **SQL names are their real spelling and quoted where needed** (`Elarion.Sql`, ADR-0185). The generated statements
  wrote every table, schema and column name as given, so a table EF Core created on Npgsql (`"WorkspaceMembers"`,
  `"UserId"`) was unreachable: PostgreSQL folded the names to lower case. A name in `[SqlRecord]` and `[SqlColumn]` is
  now the identifier's real spelling (a name given quoted is the same name; each part of a qualified name is its own),
  and every generated text quotes it unless it is a lower-case regular name and no reserved word: the key statements,
  the writes of many rows, the copy, `Select`, `Table`, the mapper's `Columns.*` constants and the column tokens. The
  snapshot is matched exactly, then by the one name that differs only in case, whose spelling the SQL adopts. Lower-case
  snake_case schemas produce the same SQL as before. **Behavior change:** without a snapshot, a mixed-case name that
  relied on folding (`[SqlRecord("Orders")]` over `orders`) is now quoted and must be written as the database spells
  it; `Columns.*` holds the quoted text, so pass the real name to `GetOrdinal`. See
  [Names and quoting](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#names-and-quoting).
- **BREAKING: registration extensions live in the namespace of the type they extend** (every package, ADR-0189).
  The `IServiceCollection` extensions (`AddElarionMigrations`, `AddElarionSettingsDataProtection`, …) are in `Microsoft.Extensions.DependencyInjection`, the `IApplicationBuilder`
  and `IEndpointRouteBuilder` ones (`MapElarionStream`, `MapElarionMcp`, `UseElarionCrossOriginProtection`, …) in
  `Microsoft.AspNetCore.Builder`, and a host calls them with the usings the SDK adds implicitly. A `using` that only
  served those calls can go. `Elarion.Substitution`, `Elarion.AspNetCore.Streams` and
  `Elarion.FeatureFlags.FeatureManagement` held nothing else and are gone: remove a `using` of them. A static call or
  `cref` that names an extension class names it in its new namespace; four classes were renamed because Microsoft has a
  class of that name there (`ElarionAuthorizationServiceCollectionExtensions`,
  `ElarionResilienceServiceCollectionExtensions`, `ElarionSqliteServiceCollectionExtensions`, and the in-memory bus's
  `InMemoryEventBusServiceCollectionExtensions`), and `MapElarionMcp` moved to `ElarionMcpEndpointRouteBuilderExtensions`.
  Types keep their namespaces.
- **`InsertManyAsync` sends one statement per chunk of rows** (`Elarion.Sql`, `Elarion.Sql.Generators`, ADR-0179). On
  PostgreSQL, a record generated under the Npgsql provider and without an array column is inserted with
  `INSERT … SELECT * FROM unnest(…)`, one array parameter per column, 5,000 rows per statement. A record with an array
  column, a record generated without Npgsql, and a suffix that does not end in `DO NOTHING` send a `DbBatch` of one-row
  inserts, 1,000 rows per batch. SQLite reuses one command per row. When the rows take more than one chunk and no
  transaction is open, the insert opens its own, so it stays all or none; a single chunk opens none. 1,000 rows went
  from 125 ms to 7 ms on a local PostgreSQL, faster than EF Core's `SaveChanges` (48 ms); `CopyInAsync` stays the
  fastest bulk load. The generated record gains `InsertManyRows`, `InsertMany` and `BindInsertArrays` under Npgsql.
  See [Insert many rows](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#insert-many-rows).
- **BREAKING: `ByKeys` answers `SqlKeys<TKey>`** (`Elarion.Sql`, `Elarion.Sql.Generators`, ADR-0179). The keys hold the
  values they were given, and a one-column key binds them as the statement's array parameter: an array or a list of
  values without a copy, a converted key through one array of provider values. `DeleteManyAsync` and
  `UpdateManyAsync` by 1,000 keys allocate a third of what they did (3.6 KB and 4.5 KB), below EF Core's
  `ExecuteDelete` and `ExecuteUpdate`. Code that read `.Length` of the keys reads `.Count`; code that needs an array
  calls `ToArray()`. A list given to `ByKeys` is read when the statement runs. Where the keys expand into an `IN`
  list (SQLite), and for a statement without its own binder of the values, the keys are read through a pooled array
  instead of a new one per statement: `FindManyAsync` and `DeleteManyAsync` by 1,000 `long` keys on SQLite allocate
  7.8 KB less.
- **BREAKING: PostgreSQL 16 or later** (`Elarion.Sql.PostgreSql`, ADR-0177). The migrations, `db migrate`,
  `db snapshot` and the other database commands refuse a server older than 16 before they lock or change anything, and
  the message names the version found. The schema snapshot's described statements use `EXPLAIN (GENERIC_PLAN)`, which
  PostgreSQL 16 introduced. Upgrade the server before upgrading Elarion.
- **BREAKING: a module reads another module's schema only through its read surface** (`Elarion`, ADR-0171). In an
  application whose modules declare their schemas, a module's SQL that reads a relation of another module's schema
  the owner does not publish with `[ReadSurface]` no longer builds (`ELMOD020`, or `ELMOD025` in the host), and one
  that writes another module's relation, published or not, neither (`ELMOD021`). Publish the relations readers need,
  usually as views, with `[ReadSurface("schema.name")]` on the owner's module class or contract assembly, and move
  writes to the owner's operations or contract. Such reads now also order the modules and their migration streams
  (`ELMOD009` reports a read cycle), and a host that composes the reader without the owner does not build
  (`ELMOD024`). See
  [Reading across modules](https://elarion.wimmesberger.dev/docs/concepts/modules#reading-across-modules).
- **BREAKING (binary): `PostgreSqlMigrationDatabase`'s constructors take a trailing optional
  `PostgreSqlModuleRoleOptions? moduleRoles`** (`Elarion.Sql.PostgreSql`, ADR-0172). Source that calls them compiles
  unchanged; an assembly compiled against the previous signature must be rebuilt.
- **A database ahead of the migration plan is refused** (`Elarion.Sql`). A stream whose history records a
  version above every version its plan knows (its versioned steps and baseline scripts) was migrated by a newer
  release; `ValidateAsync` now reports it and `MigrateAsync` refuses it before any step runs, naming the stream, the
  newest recorded version and step, and the newest version the plan knows. Before, the older plan ran on it. Recorded
  steps below the newest known version that the plan no longer holds are still ignored. The deployment that moves a
  module out of the application's stream, when the module's old steps were that stream's newest, sets the new
  `MigrationOptions.AheadOfPlan = AheadOfPlanPolicy.Ignore` once or adds a step of the application's own. See
  [A downgrade is refused](https://elarion.wimmesberger.dev/docs/capabilities/migrations#a-downgrade-is-refused).
- **BREAKING: `[ProducesError]` declares forwarded and decorator errors only** (`Elarion.Abstractions`, ADR-0170). The
  attribute applies to classes: `[assembly: ProducesError(...)]` no longer compiles, and on an `[AppModule]` class it is
  reported (`ELRPC022`) instead of declaring the error for the module's operations. Migrate a handler's own error to a
  case: write `[DeclaredError("clients.not_found", ErrorKind.NotFound)] record ClientNotFound(Guid ClientId)`, return
  `Result<Response, ClientNotFound>` and `new ClientNotFound(id)` instead of `AppError.NotFound(...)`, and drop the
  handler's, module's or assembly's `[ProducesError]` for it. The code on the wire becomes the case's own code: a client
  that matched the kind-default code (`not_found`) matches the new code or the kind. Keep `[ProducesError]` on a handler
  for an error it forwards by code (`paging.sort_key_unknown`, `settings.pinned`) and on a decorator.
- **The samples and the module template declare their errors as cases** (ADR-0170). Billing, TimeTracking,
  EdgeTelemetry and `dotnet new elarion-module` return `ClientNotFound`, `WorkerUnknown`, `DeviceNotFound`,
  `OwnerUnknown` and the like; Billing's `IAccountStanding.EnsureCanInvoiceAsync` returns
  `Result<Unit, CreditLimitExceeded>`, which `CreateInvoice` returns as its own case.
- **BREAKING: what serves the operation wire is named after operations** (ADR-0169). The schema export moved from
  `Elarion.JsonRpc` to the new package `Elarion.Schema`: `JsonRpcSchemaExporter`, `JsonRpcSchemaExportOptions` and
  `JsonRpcSchemaGeneration` are `OperationSchemaExporter`, `OperationSchemaExportOptions` and
  `OperationSchemaGeneration` in the namespace `Elarion.Schema`, and the overload that took a `JsonRpcDispatcher` is
  gone (pass `dispatcher.Registry`). The build properties of `Elarion.AspNetCore.SchemaGeneration` lose `JsonRpc`:
  `ElarionGenerateSchema`, `ElarionGenerateSchemaOnBuild`, `ElarionSchemaOutputPath`, `ElarionSchemaOutputDirectory`,
  `ElarionSchemaFileName`, `ElarionSchemaEnvironment`, `ElarionSchemaApplicationArguments`,
  `ElarionSchemaGenerationOptions`, the target `GenerateElarionSchema`, and the environment variables
  `ELARION_SCHEMA_GENERATION` and `ELARION_SCHEMA_OUTPUT`. The npm package `@swimmesberger/elarion-jsonrpc-client-generator`
  is `@swimmesberger/elarion-client-generator`, with the bin `elarion-client-generator`. `Elarion.AspNetCore` no longer
  references `Elarion.JsonRpc`, which now holds MCP's JSON-RPC format and `JsonRpcDispatcher` only. The `ELRPC`
  diagnostics keep their ids and take the category `Elarion.Operations`.
  **Migration:** rename the properties in the project file (`ElarionJsonRpc…` → `Elarion…`, for example
  `<ElarionGenerateSchema>true</ElarionGenerateSchema>`), replace `using Elarion.JsonRpc;` with `using Elarion.Schema;`
  where code exports the schema or checks `OperationSchemaGeneration.IsRunning`, reference `Elarion.JsonRpc` yourself
  only where a custom transport uses `JsonRpcDispatcher`, and in the frontend replace the dependency and the `gen`
  script: `npm rm @swimmesberger/elarion-jsonrpc-client-generator && npm i -D @swimmesberger/elarion-client-generator`,
  `elarion-client-generator --schema … --out …`. The generated files are unchanged apart from their header.
- **BREAKING: `RunElarionCommandAsync` moved to Elarion core** (ADR-0163). The application command line is an entry of
  `Elarion` in the `Microsoft.Extensions.Hosting` namespace, and `Elarion.Sql` adds the database commands to it
  as an `IElarionCommand` when the host calls `AddElarionMigrations`. A host on the Web or Worker SDK gets the namespace through its implicit usings and changes
  nothing; any other host adds `using Microsoft.Extensions.Hosting;`, and a `using Elarion.Migrations;` kept only for
  this call can go.
- **BREAKING: the generated TypeScript client calls the operation wire** (`@swimmesberger/elarion-jsonrpc-client-generator`,
  ADR-0161). `rpc.invoices.create(input)` is unchanged; the client sends to `{url}/{operation}`, `QUERY` for a query
  (`queryMethod: 'POST'` sends `POST`), and the idempotency key in the `Idempotency-Key` header. `url` is optional
  and defaults to the exported `rpcPrefix`; set it to the prefix's full URL (`https://api.example.com/rpc`), no longer
  to the JSON-RPC endpoint. `RpcError` carries `status` and `kind` in place of `rpcCode`, and its constructor takes the
  status and the problem details; `idGenerator` and the `batch` instrumentation field are gone. Regenerate the client
  and replace checks of `rpcCode` with `status` or `kind`. A client generated from a module's schema exports
  `rpcModule`. The headless UI package reads a failed command's `status` and `kind`.
- **BREAKING: the schema export runs the application until its host starts** (`Elarion.AspNetCore.SchemaGeneration.Tool`,
  ADR-0161), inert: no server, no hosted service but the web host's own. Code between `Build()` and `Run()` now runs
  under the export; move work that needs a database or another service into a hosted service.
- **BREAKING: `HandlerTransports.JsonRpc` and `ElarionCapability.JsonRpc` are `Rpc`** (ADR-0161), with no alias. A
  `Transports` argument or a capability check that named them uses `OperationTransports.Rpc` and
  `ElarionCapability.Rpc`.
- **`ELRPC003` no longer reports two modules declaring one operation**: that is `ELMOD019` (ADR-0162).
- **`SqlColumns` is a reserved member name on a `[SqlRecord]`** (`ELSQL011`, ADR-0159): the generator writes the
  record's column tokens there. Rename a member of that name; a mapped column keeps its SQL name with
  `[SqlColumn("…")]`.
- **BREAKING: the statement surface of the SQL session is `ISqlStatementSession`** (`Elarion.Sql`, ADR-0160).
  `ISqlSession` and the new `ISqlOwnStoreSession` both derive from it, and the statement extensions (`QueryAsync`,
  `ExecuteAsync`, the key and archive statements, the locks) take it, so they run on either session. Calling code is
  unaffected; a class that implemented `ISqlSession` itself implements the same members as before. A scope's
  `ISqlSession` now refuses a routed database (`AddElarionSqlDatabase<T>()`) that answers another data source after
  the scope's first statement: route once per scope.
- **The scheduler claims, role leases and app passwords live in the application's own store** (ADR-0160): their
  streams are its set, and they open their sessions on `ISqlOwnStoreDatabase`. On a host with one database
  that is the same database as before; nothing changes there.
- **BREAKING: `Elarion.Paging`, now in `Elarion.Sql`, no longer depends on EF Core, and the `IQueryable` paging helpers move to
  `Elarion.EntityFrameworkCore`** (ADR-0158). `ToKeysetPageAsync`, `ToOffsetPageAsync` and
  `QueryablePagingExtensions.DefaultMaxSize` keep their namespace (`Elarion.Paging`); a project that used them through
  the package `Elarion.Paging` alone references `Elarion.EntityFrameworkCore`.
- **BREAKING: `SortBy` is a reserved member name of a `[SqlRecord]`** (`Elarion.Sql`, `ELSQL011`), for the generated
  sortable columns. Rename a member called `SortBy`; a column can keep its SQL name with `[SqlColumn("sort_by")]`.
- **BREAKING: the caller who built a data source owns it** (`Elarion.Sql.PostgreSql`, ADR-0154).
  `AddElarionPostgreSql(dataSource)` no longer disposes the `NpgsqlDataSource` it was given when the service provider
  is disposed, so one source can serve several hosts. A host that relied on the container to dispose it disposes it
  itself after the host stops. The connection-string overload is unchanged: the container disposes the source it
  built.
- **A custom `IMigrationDatabaseTools` implements `EmptyTablesAsync`** (`Elarion.Sql`). A provider outside the
  repository adds the member; a custom `IMigrationRunner` may implement `RunRepeatableStepsAsync`, whose default
  throws `NotSupportedException`.
- **BREAKING: `RowLockMode` moves to `Elarion.Abstractions.Coordination`, and the mode of a row lock is always
  written** (`Elarion.EntityFrameworkCore`, ADR-0151, spec 0024). Import
  `Elarion.Abstractions.Coordination` where code names `RowLockMode`. `LockRowAsync<T>(id, ct)` without a mode, a
  `RowLockOptions` without `Mode`, and `LockRowsAsync` without a mode or options no longer build: write
  `RowLockMode.NoKeyUpdate` for a row that is changed next, `RowLockMode.Update` (the former default) for one that is
  deleted or whose key changes. `LockRowsAsync(ids, mode, ct)` is new.
- **The EF Core lock helpers accept SQLite** (`Elarion.EntityFrameworkCore`, ADR-0151). Inside an EF Core
  transaction on SQLite they hold through the transaction's write lock: `LockRowAsync` still answers whether a visible
  row has the key, the advisory locks return and `TryAdvisoryLockAsync` answers `true`. Outside a transaction they are
  refused, and every provider other than PostgreSQL and SQLite still is.
- **BREAKING: a host composes Elarion with one call, `builder.AddElarion(elarion => …)`** (ADR-0152, spec 0025,
  supersedes ADR-0135). The generated entry, on `IHostApplicationBuilder`, composes the modules, builds the one handler
  dispatcher that JSON-RPC, MCP and the session operation share, registers the kernel services of the host and of every
  referenced Elarion assembly, and calls the default of every package the host references: a package that registers
  something publishes an `IElarionPackageDefaults`, so referencing `Elarion.Validation`, `Elarion.Resilience`, `Elarion.Messaging.Outbox`, `Elarion.Sql.PostgreSql`,
  `Elarion.Auditing`, `Elarion.AspNetCore`, `Elarion.AspNetCore.Mcp` or
  `Elarion.AspNetCore.OpenApi` is the registration, where it matters only when a composed module uses the capability
  or the host names PostgreSQL. The host names its database (`UsePostgreSql`, `UseSqlite`, or `UseInMemory()` for the
  in-memory stand-ins, which nothing registers as a side effect any more) and, where it wants, the claims of the
  current user (`UseCurrentUser`), the permission grants (`UseAuthorization`), MCP (`UseMcp`) and the OpenAPI document
  (`UseOpenApi`). On the application, `app.UseElarion()` adds the current-user middleware and `app.MapElarion()` maps
  every Elarion route into one route group: the module routes, `/rpc`, `/session`, MCP and `/openapi/v1.json`.
  The host refuses to build or start, one line per gap after `The host cannot start:`, when it names no database, when
  a composed module uses a capability whose provider is missing (`[Idempotent]`, `[Auditable]`, `[Cacheable]`,
  `[Resilient]`, a feature gate, an inbox consumer, a transaction), when a SQL database has no connection string, or
  when a web host never called `app.MapElarion()`. Without `UseAuthorization` the host grants nothing and warns at
  start. `Elarion.AspNetCore.Mcp` references `Elarion.AspNetCore`. See
  [Hosting](https://elarion.wimmesberger.dev/docs/capabilities/hosting).
- **BREAKING: generation is on when the `Elarion` package is referenced** (ADR-0152, spec 0025). Every generator runs
  in every assembly that references the package, without an attribute; an executable that is no test project gets
  the bootstrapper and the composition entry. A test project gets none, and a tool executable gets one unless it
  sets `ElarionBootstrapper=false`. Inside this repository, a project that references the generator as a project
  imports `buildTransitive/Elarion.targets`. Migration: delete `[assembly: UseElarion]`, the `[assembly: Generate…]`
  triggers and `[assembly: GenerateModuleBootstrapper]`; a library that should not generate sets
  `<ElarionGeneration>false</ElarionGeneration>`.
- **BREAKING: `ELVAL002` is an error** (`Elarion.Validation`, ADR-0152). A request or `[ValidationRoot]` type with
  validation attributes in an assembly that does not reference `Elarion.Validation` no longer builds. Migration:
  reference the package, or remove the attributes. `ELPIPE007` now reports a host-wide decorator in an assembly that
  gets no bootstrapper.
- **BREAKING: the JSON-RPC and MCP telemetry is named `Elarion.JsonRpc`** (`Elarion.JsonRpc`), not `JsonRpc`, so
  `Elarion.*` covers every source and meter of the framework. Migration: a host that names the source or meter as a
  string replaces `"JsonRpc"` with `"Elarion.JsonRpc"`; `JsonRpcTelemetry.ActivitySourceName` and `MeterName` follow
  on their own.
- **BREAKING: an enum column of a `[SqlRecord]` is stored by its name** (`Elarion.Sql`, ADR-0144, spec 0017). The
  generated mapper writes the enum's first declared name for its value and reads any declared name; a `[Flags]` enum
  stays a number. An enum in a hand-written statement binds the same way. Migration: an application whose enum
  columns hold numbers adds `[assembly: UseElarionSql(EnumStorage = SqlEnumStorage.Number)]`, or `[SqlEnum(SqlEnumStorage.Number)]`
  on the enum, or migrates the columns to text. An enum that only hand-written statements use declares `[SqlEnum]`.
- **BREAKING: every `DateTimeOffset` binds as its UTC instant** (`Elarion.Sql`, spec 0017), in the generated
  binders and in hand-written statements; on SQLite the stored text has the offset `+00:00`, so it orders by instant.
- **Npgsql parameter types are set only on an Npgsql parameter** (`Elarion.Sql`): the code generated under
  `[UseElarionSql(Provider = SqlProvider.Npgsql)]` (`jsonb`, `xid`, a data type name) no longer casts, so the assembly
  runs its portable records on SQLite too.
- **BREAKING: `ELRPC016` checks every type the framework serializes for a module, and only what the generated
  metadata does not describe** (ADR-0149, spec 0022). Besides a handler's request and response it now checks a
  stream handler's request and item, the module's events and its `[SqlJson]` properties, and it
  no longer asks for a context line for a type the generated metadata describes. Its message says why the generator
  refused the type.
- **BREAKING: a module's JSON contexts are found by namespace, and every handler contract type must be in one**
  (ADR-0149, spec 0022). The module's generated registration contributes every `JsonSerializerContext` under the
  module's namespace (or in one of its module parts) to the canonical JSON options; the `GetJsonTypeInfoResolver()`
  hook is gone, and so are the bootstrapper's `GetAllJsonTypeInfoResolvers()` and the module hook's manifest flag
  (the manifest key is now `Elarion.Manifest.Module.v3`). `ELRPC016` is now an **error**: a module's handler on a
  transport whose request or response type, declared by the module, is neither listed in nor reached by a context of
  the module fails the build instead of the first call. A code fix adds the missing
  `[JsonSerializable(typeof(T))]` line (with a `TypeInfoPropertyName` for a nested type) or creates
  `{Module}JsonContext` beside the module class. As an error it found five handler types missing from a sample's
  context, each of which failed only on its first call. See
  [A module's JSON contexts](https://elarion.wimmesberger.dev/docs/capabilities/serialization#a-modules-json-contexts).
- **BREAKING: the outbox, idempotency and the scheduling claims are written once against the SQL session; their EF
  Core packages are gone** (ADR-0145, spec 0018). A store no longer lives in the application's `DbContext`: it writes
  on the scope's SQL session, so its rows commit with the handler's writes whether the handler used the session or
  an EF Core context enlisted in it, and its tables come from a migration stream of its own. Removed, without an
  alias: the packages `Elarion.Idempotency.EntityFrameworkCore`, `Elarion.Scheduling.EntityFrameworkCore` and
  the outbox's bundled generator `Elarion.Messaging.Outbox.Generators`, with theirs; `[GenerateElarionOutbox]`,
  `UseElarionOutbox()`, `AddElarionOutbox<TDbContext>()`, `EfCoreOutboxStore` and `ELOBX001`;
  `[GenerateElarionIdempotencyKeys]`, `ApplyElarionIdempotencyKeys()`, `AddElarionIdempotencyEntityFrameworkCore<TDbContext>()`
  and `ELIDEMEF001`; `[GenerateElarionSchedulerClaims]`, `UseElarionSchedulerClaims()`,
  `AddElarionSchedulerEntityFrameworkCore<TDbContext>()` and `ELSCH001`. `IOutboxStore`, `OutboxMessage`, the
  outbox's bus, dispatcher and delivery worker are internal now. The outbox keeps its table on PostgreSQL (the EF
  store's SQLite support never worked: SQLite cannot order or compare its timestamps), and its claim takes
  `FOR UPDATE SKIP LOCKED`, so concurrent workers take disjoint batches without waiting.
- **BREAKING: the role leases are written once against the SQL session** (`Elarion.Sql.PostgreSql`,
  ADR-0145, spec 0018). A lease acquires, renews and releases on a session of its own instead of the application's
  `DbContext`, so an EF-free host elects role holders too, and `elarion_role_leases` comes from the migration stream
  `Elarion.Coordination` (`elarion_coordination_schema_history`), whose first step creates it only where it is
  missing and refuses a database other than PostgreSQL. Removed, without an alias: the bundled generator
  `Elarion.Coordination.PostgreSql.Generators`, `[GenerateElarionRoleLeases]`, `UseElarionRoleLeases()`,
  `RoleLeaseEntity` and `ELROLE001`; `PostgreSqlRoleLease` is internal. `AddElarionPostgreSqlRoleLease`
  loses its `<TDbContext>` type argument.
- **BREAKING: the app-password store is written once against the SQL session; `Elarion.AppPasswords.EntityFrameworkCore`
  is gone** (ADR-0145, spec 0018). Removed, without an alias: the package and its bundled generator
  `Elarion.AppPasswords.EntityFrameworkCore.Generators`, `[GenerateElarionAppPasswords]`, `UseElarionAppPasswords()`,
  `AddElarionAppPasswordsEntityFrameworkCore<TDbContext>()`, `EfCoreAppPasswordStore<TDbContext>`,
  `AppPasswordEntity`, `AppPasswordModelBuilderExtensions.MaxHashLength` and `ELAPW001`. The store keeps its table on
  PostgreSQL.
- **BREAKING: the device identity stores are written once against the SQL session;
  `Elarion.Devices.EntityFrameworkCore` is gone** (ADR-0145, spec 0018). Removed, without an alias: the package and its
  bundled generator `Elarion.Devices.EntityFrameworkCore.Generators`, `[GenerateElarionDeviceIdentity]`,
  `UseElarionDeviceIdentity()`, `AddElarionDeviceIdentityEntityFrameworkCore<TDbContext>()`,
  `EfCoreDeviceKeyStore<TDbContext>`, `EfCoreDevicePairingCodeStore<TDbContext>`, `DeviceKeyEntity`,
  `DevicePairingCodeEntity`, `DeviceIdentityEntitySql` and `ELDEV001`. The stores keep their tables on PostgreSQL.
- **BREAKING: the resource-grants store and point check move to `Elarion.Sql.PostgreSql`, written once
  against the SQL session** (ADR-0145, spec 0018). `Elarion.EntityFrameworkCore` keeps the filter check
  (`AddElarionResourceFilterCheck`) and the read side of the `[ResourceFilter] Shared` rule (`IResourceGrantSource`,
  `ResourceGrantEntity`). Removed, without an alias: `AddElarionResourceAuthorization<TDbContext>()`,
  `EfCoreResourceGrantStore<TDbContext>`, `[GenerateElarionResourceGrants]` with its bundled generator
  `Elarion.Authorization.EntityFrameworkCore.Generators`, `ELRG001`, and the `tableName`, `schema` and `snakeCase`
  parameters of `ApplyElarionResourceGrants()`, which is now a read mapping of the fixed table
  `elarion_resource_grants`, excluded from EF Core migrations. The store keeps its table on PostgreSQL.
- **BREAKING: the WebDAV collection store is written once against the SQL session; its EF Core package is gone**
  (ADR-0145, spec 0018). The store of published calendars and address books no longer lives in the application's
  `DbContext`: it writes on the scope's SQL session, so a publish commits and rolls back with the handler's writes
  whether the handler used the session or an EF Core context enlisted in it, and a publish outside a unit of work
  commits on its own. Removed, without an alias: the packages `Elarion.WebDav.EntityFrameworkCore` and
  `Elarion.WebDav.EntityFrameworkCore.Generators`, with `[GenerateElarionDavStore]`, `UseElarionDavStore()`,
  `DavStoreModelBuilderExtensions`, `AddElarionWebDavEntityFrameworkCore<TDbContext>()`, `EfCoreDavCollectionStore`,
  the entities `DavCollectionEntity`, `DavObjectEntity` and `DavChangeEntity`, and `ELDAV001`.
- **BREAKING: the PostgreSQL blob store and staged-upload store are written once against the SQL session**
  (`Elarion.Blobs.PostgreSql`, ADR-0145, spec 0018). The stores no longer live in the application's `DbContext`: they
  write on the scope's SQL session, so they work in an EF-free host too, a save, commit or delete inside a unit of work
  commits and rolls back with the handler's writes whether those went through the session or an enlisted context, and
  their tables come from migration streams of their own. A save, commit or delete outside a unit of work is durable at
  once (a save opens one of its own, so metadata, content and hash still land together); the EF store deferred a
  commit to the context's next `SaveChangesAsync`, and its delete saved everything else the context tracked.
  Streaming reads draw their connection from the SQL session's data source instead of cloning the context's. Removed,
  without an alias: the bundled generator `Elarion.Blobs.PostgreSql.Generators` with `ELBLB001` and `ELBLB002`;
  `[GenerateElarionBlobStorage]`, `[GenerateElarionStagedUploads]`, `UseElarionBlobStorage()` and
  `UseElarionStagedUploads()`, with their table, schema and `snakeCase` overrides; the type argument of
  `AddElarionPostgreSqlBlobStore`, `AddElarionPostgreSqlBlobLifecycle` and `AddElarionPostgreSqlStagedUploads`. The
  stores and their row types (`PostgreSqlBlobStore`, `PostgreSqlStagedUploadStore`, `StoredBlob`, `StagedUploadRow`)
  are internal now; the package no longer references EF Core.
- **BREAKING: the settings store is written once against the SQL session; `Elarion.Settings.EntityFrameworkCore` is
  gone** (ADR-0145, spec 0018). The store writes on the scope's SQL session, on PostgreSQL or SQLite, and its table
  comes from the migration stream `Elarion.Settings`. The watches hear of a change with the commit of the session, so whichever way the
  handler wrote. Removed, without an alias: the packages `Elarion.Settings.EntityFrameworkCore` and its bundled generator,
  `[GenerateElarionSettings]`, `UseElarionSettings()`, `AddElarionSettingsEntityFrameworkCore<TDbContext>()`,
  `EfCoreSettingsStore<TDbContext>`, the `Setting` entity, `IEfCoreSettingsChangeNotifier` and `ELSET001`.
- **BREAKING: the Web Push stores are written once against the SQL session; `Elarion.WebPush.EntityFrameworkCore` is
  gone** (ADR-0145, spec 0018). The subscription store writes on the scope's SQL session, so a subscribe commits with
  the handler's writes whichever way the handler wrote, and the VAPID key store on a session of its own, on PostgreSQL
  or SQLite; their tables come from the migration stream `Elarion.WebPush`. Removed, without an alias: the packages
  `Elarion.WebPush.EntityFrameworkCore` and its bundled generator, `[GenerateElarionWebPush]`, `UseElarionWebPush()`,
  `AddElarionWebPushEntityFrameworkCore<TDbContext>()`, `EfCorePushSubscriptionStore<TDbContext>`,
  `EfCoreVapidKeyStore<TDbContext>`, `PushSubscriptionEntity`, `VapidKeyEntity` and `ELWP001`. The stores' statements
  no longer go through the application's EF Core model, so a model-wide value converter no longer applies to them: they
  write the provider's default forms (on SQLite, the id as upper-case text and timestamps as text, as EF Core's SQLite
  provider does without a converter).
- **BREAKING: the audit trail is written once against the SQL session** (ADR-0045, ADR-0145, spec 0018). The trail writes `elarion_audit_log` on the request's SQL
  session (package `Elarion.Auditing`), and its table comes from the migration stream `Elarion.Auditing`
  instead of the application's EF Core model. The trail learns that its transaction committed from the session, not
  from an EF Core transaction interceptor. Removed, without an alias: `AddElarionAuditingEntityFrameworkCore<TDbContext>()`
  (now `AddElarionPostgreSqlAuditing()`; change capture is removed too, see Removed), `EfCoreAuditTrail<TDbContext>`, `AuditLogEntry`, `[GenerateElarionAuditing]` with its bundled generator
  `Elarion.Auditing.EntityFrameworkCore.Generators`, `UseElarionAuditing()`, `ELAUD001`; `AuditRetentionOptions`
  moved to `Elarion.Auditing`. The framework no longer maps the table into your model, so an audit screen
  reads it with a statement or an entity of its own.
- **No `AddElarionSqlMappers` for an assembly whose `[SqlRecord]`s are all internal** (`Elarion.Sql`): no other
  assembly can name those mappers, and the assembly reaches each through the record's static mapper. A package with
  internal records, such as the framework's stores, therefore no longer makes the host's own `AddElarionSqlMappers()`
  call ambiguous.
- **BREAKING: an aborted transaction runs again, and a lock wait ends after five seconds** (`Elarion`, ADR-0147,
  spec 0020). When the database aborts a command's transaction with a serialization failure or a deadlock, the owner
  of the unit of work (the transaction stage, or the idempotency stage of an `[Idempotent]` command or an inboxed
  consumer) discards what the run left behind (after-commit work, the change trackers of the enlisted contexts, the
  audit changes), waits a short random delay and runs the handler and the commit again, up to three runs in all;
  only then is `concurrency.contended` answered. A nested handler that joined another's transaction is repeated with
  it. Stale rows, lock timeouts, lost connections and previews are not run again. Every command's transaction also
  sets `SET LOCAL lock_timeout` to five seconds on PostgreSQL, so a blocked statement answers `concurrency.locked`
  instead of waiting until the HTTP timeout. See
  [Persistence and transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#an-aborted-transaction-runs-again).
- **BREAKING: `[Transaction]` replaces `[TransactionIsolation]`** (`Elarion.Abstractions`, ADR-0147, spec 0020).
  `[Transaction(IsolationLevel.Serializable, LockTimeout = "2s", Retries = 5)]` declares a command's isolation
  level, lock timeout and number of repeated runs; each part is optional. The generator reads it at build time and
  passes it to the stage that owns the unit of work, so it now also applies to `[Idempotent]` commands and inboxed
  consumers (the isolation level and the runs; their claim sets the lock timeout), and the runtime reflection that
  read `[TransactionIsolation]` is gone. See
  [Persistence and transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#declaring-the-transaction).
- **BREAKING: the SQL session is the unit of work; the unit of work per `DbContext` is gone** (ADR-0142, spec 0015).
  `AddElarionUnitOfWork<TDbContext>()`, `EfUnitOfWork<TDbContext>`, `AddElarionSqlUnitOfWork()`,
  `AddElarionSqlSession()` and `SqlUnitOfWork` are removed, and so is the unreleased package
  `Elarion.EntityFrameworkCore.Sqlite` with `AddElarionSqliteUnitOfWork<TDbContext>()`.
  Migration: an EF host
  replaces `AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString))` and `AddElarionUnitOfWork<AppDbContext>()`
  with `AddElarionPostgreSql(connectionString)` (package `Elarion.Sql.PostgreSql`) and
  `AddElarionDbContext<AppDbContext>((o, connection) => o.UseNpgsql(connection))`; on SQLite, `AddElarionSqlite` and
  `o.UseSqlite(connection)`. An EF-free host deletes its `AddElarionSqlUnitOfWork()` or `AddElarionSqlSession()` call.
  A handler that began a transaction with `db.Database.BeginTransactionAsync()` begins it on the injected
  `IUnitOfWork` instead, so the session's statements and every other context join it. A context's
  `TransactionCommitting` interceptor now runs after the session committed and can no longer veto the commit, and a
  context on the session cannot be pooled.
- **BREAKING: `ConfigureEntities` is renamed `ConfigureElarion`** (`Elarion.EntityFrameworkCore`): call
  `ConfigureElarion(modelBuilder)` from `OnModelCreating`. A context that called `modelBuilder.UseElarion{Feature}()`
  for a feature may put `[GenerateElarion{Feature}]` on the context instead; use one or the other, not both.
- **BREAKING: `BaselineAsync` and `ResolveFailedAsync` take an optional `stream`** before the cancellation token
  (ADR-0143); `null` is the application's stream. A call that passed the token by position names it:
  `BaselineAsync("…", "…", cancellationToken: ct)`, `ResolveFailedAsync("…", ResolveAction.Retry, cancellationToken: ct)`.
- **BREAKING: the migration provider seam asks for a history by location** (ADR-0143). `IMigrationSession` loses
  its history methods (`EnsureHistoryTableAsync`, `HistoryTableExistsAsync`, `LoadHistoryAsync`, `InsertHistoryRowAsync`,
  `DeleteHistoryRowAsync`, `MarkHistoryRowAppliedAsync`) and gains `GetHistory(MigrationHistoryLocation)`,
  which returns an `IMigrationHistory`; a provider outside the framework moves its history code there. The
  `MigrationRunner` constructor takes the registered streams as an optional last parameter.
- **BREAKING: every operation requires its own permission by default** (ADR-0141, spec 0014). An operation that
  declares no requirement now requires an authenticated caller holding the permission named like it
  (`[Operation("invoices.create")]` requires `invoices.create`; a bare `[Operation]` its inferred
  `{module}.{operation}`). A declared `[RequirePermission]`, `[RequirePermissionFor]`, `[RequireRole]`,
  `[RequireClaim]`, `[RequirePolicy]` or `[RequireAuthenticated]` replaces it; `[RequireResource]` adds to it;
  `[AllowAnonymous]` takes none, and a handler without `[Operation]` has no permission. The permission joins the
  catalog, the schema's `requires` and the generated client, and every such operation declares the `unauthorized`
  and `forbidden` errors. A singleton operation that takes it is `ELSG013`.
  **Migration:** add a grant line to every host, usually
  `AddElarionAuthorization(grants => grants.GrantAll("admin"))` or `grants.GrantAllToAuthenticated()` (or
  `GrantFromClaims()` when the identity provider issues the operation names as permission claims); mark public
  operations (sign-in, health, public reads) `[AllowAnonymous]`; make a singleton operation `[AllowAnonymous]` or
  scoped; replace `[assembly: ElarionAuthorizationDefaults]` by nothing, or by `[RequireAuthenticated]` on the
  handlers that need only a signed-in caller. Role grants and seeded claims that list `{resource}.read` and
  `{resource}.write` switch to the operation names, or to the catalog's `Queries`/`Commands` groups.
- **BREAKING: a command invalidates the cache of its resources** (ADR-0141). Without `[CacheInvalidate]`, a command
  that answers a `Result` evicts the operation's resources (the name's prefix and `[Writes]`) in the `Global` scope
  after it succeeds, when a handler cache is registered; without one nothing is attached. `[Cacheable]` and
  `[CacheInvalidate]` without tags use the same resources, and `ELCACHE002` now fires only when there is no tag and
  no resource. **Migration:** drop tags that repeat the resource; a command whose writes must not evict declares
  `[Writes(IncludeNameResource = false)]`.
- **An audit record names the operation's resource** when neither `[Auditable(Resource = …)]` nor
  `IAuditScope.SetResource` names one (`invoices.create` records `invoices`).
- **`ClaimsPermissionChecker`, `AuthorizationDecorator`, `AuthorizationGate` and `StreamAuthorizationDecorator` take
  the operation permission**: the decorators and the gate an optional `operationPermission` argument (generated code
  passes it), the checker the grants through `AuthorizationOptions`.
- **BREAKING: a concurrency failure is no longer an unexpected error** (ADR-0138). A stale row, a serialization
  failure, a deadlock or a lock timeout in a command was an exception answered `internal` (HTTP 500, JSON-RPC
  `-32603`); it is now a `Conflict` (HTTP 409, JSON-RPC `-32002`) with one of the `concurrency.*` codes. A client that
  branched on `internal` branches on the code; a translator that answered `40001`, `40P01` or
  `DbUpdateConcurrencyException` can be deleted (or keep answering: translators are asked first). `[Resilient]` no
  longer runs such a command again, because the answer is a result; the caller sends it again. A query, a handler
  whose response is not a `Result`, and an integration-event consumer keep the exception.
- **BREAKING: `TransactionDecorator` takes the registered `IConcurrencyFailureClassifier`s** as its fourth
  constructor parameter, and the handler's metadata and a logger factory as optional ones. Generated code passes
  them; a test that constructs the decorator passes `[]`.
- **The `[Idempotent]` decorator asks the registered `IUnitOfWorkFailureTranslator`s**, as `TransactionDecorator`
  does, for an exception from the begin through the commit. A translator's or the framework's answer is never
  stored as the key's outcome: the key is given up, and the same key runs the command again.
- **The generated TypeScript client retries `concurrency.contended` and `concurrency.locked`**: `isRetryable` is true
  for them and false for `concurrency.conflict`.
- **BREAKING: `InsertAsync` returns the row as stored** (`Elarion.Sql`, ADR-0137). It returned the number of
  affected rows; it now returns `Task<T>`, with every `[SqlGenerated]` column read back. A caller that used the count
  drops it (an insert that does not throw inserted one row). `ISqlRecord<T>` gains `InsertReturningCommandText` and
  `BindInsertParameters`, both generated; the `Insert` constant leaves generated columns out.
- **BREAKING: the packages target `net11.0` only** (ADR-0136). The `net10.0` assets are gone, so an application
  moves to .NET 11 before it takes this version; .NET 10 and .NET 11 end support on the same day (2028-11-14).
  One framework means one behaviour: validation, the OpenAPI document (3.2 by default) and the async model no
  longer differ by target, and every published build is the build the tests ran. `Elarion.AspNetCore.SchemaGeneration`
  ships one tool build (`tools/net11.0/`). The packages no longer depend on the Microsoft.Extensions abstractions
  packages, which .NET 11 provides.
- **BREAKING: the module model** (ADR-0140, spec 0013). Membership, dependencies and switching follow one rule
  in every layout, and the module's author no longer decides what only the application knows.
  - A type belongs to the module whose `[AppModule]` namespace contains it **inside the assembly that declares the
    module**, or to the module its assembly names with `[assembly: ModulePart]`/`[assembly: ModuleContracts]`.
    Namespaces no longer match across assemblies: a host handler under a referenced module's namespace now belongs
    to no module, is reported (`ELHTTP003`/`ELRPC001`) and mapped ungated. Move it into the module's assembly.
  - `AppModuleKind` and `[AppModule(Kind = …)]` are removed. A module is always on unless the host names it in
    `[assembly: SwitchableModules("A", "B")]`; only then does `Modules:{Name}:Enabled` switch it. Configuration that
    switches off any other module refuses start. `IsModuleEnabled` answers `false` for a name no composed module
    carries. A name in `SwitchableModules` that no module carries is `ELMOD014`.
  - `[AppModule(DependsOn = …)]`, `ELMOD008` and `ELMOD010` are removed; the dependencies are derived. Module order
    can change for an application that relied on a Core module initializing first without injecting its types.
  - The manifest's module entry is `Elarion.Manifest.Module.v2`; an assembly built with an older generator publishes
    no module a current host reads, and is rebuilt.
- **BREAKING: the handler pipeline has fixed stages and named slots** (`Elarion.Abstractions`, `Elarion`, ADR-0146,
  spec 0019). The framework places its own stages, now including the **transaction stage**: every command, and every
  `[AllowDuplicates]` integration-event consumer, runs in a transaction when an `IUnitOfWork` is registered, unless it
  is `[NoTransaction]` or idempotency or the inbox already owns its unit of work. An application decorator is an open
  generic decorator marked `[HandlerDecorator(PipelineSlot.Outer | Admitted | Inner)]`: it wraps every handler of its
  module, or of its assembly outside a module, at that slot — `Outer` outside authorization, `Admitted` after
  validation and outside the transaction, `Inner` inside the transaction — narrowed by its generic constraints and
  `AppliesTo`, ordered within the slot by `Order`. `HostWide = true` in the host assembly wraps the handlers of every
  referenced assembly too: the bootstrapper generates an `IHandlerPipelineContributor` that the generated pipelines of
  referenced assemblies ask, once per handler, at each slot; a host-wide decorator's `[ProducesError]` codes reach
  their contracts. New diagnostics `ELPIPE005` (a `[HandlerDecorator]` the pipeline cannot construct), `ELPIPE006` (a
  host-wide decorator with generic constraints) and `ELPIPE007` (a host-wide decorator outside the host). Every command
  without `[NoTransaction]` now declares the three `concurrency.*` codes, whether or not the application listed a
  transaction decorator before. A decorator of a referenced library is no longer picked up through a list; compose it
  in a decorator of your own. See
  [Decorator pipelines](https://elarion.wimmesberger.dev/docs/concepts/decorator-pipelines).

### Removed
- **`RunEachInTransactionAsync` and the advisory locks of a `DbContext`** (`Elarion.EntityFrameworkCore`, spec 0152, ADR-0303)
  **[BREAKING]**. Put the context on the session first, with `UseDbContext<T>` in place of `AddDbContext<T>`. Without that the replacement
  below reports its items as committed and the rows of the context are not written. Then:

  | Before | Now |
  | --- | --- |
  | `db.RunEachInTransactionAsync(ids, work, logger, ct)` | `unitOfWork.RunEachInTransactionAsync(ids, work, logger, ct)` on the injected `IUnitOfWork` |
  | `db.AdvisoryLockAsync(scope, key, ct)`, `TryAdvisoryLockAsync`, `AdvisoryLockAllAsync` | the same methods on the injected `ISqlSession`, whose transaction is the context's; the keys are the same |
  | `UseUnenforcedElarionLocks()` on a test's options | nothing: test a handler that locks on PostgreSQL or on a SQLite file |

  `LockRowAsync` and `LockRowsAsync` stay: they lock a row through the entity's query filters.
- **Elarion's EF Core model of ASP.NET Core Identity** (`Elarion.EntityFrameworkCore.Identity` and `Elarion.AspNetCore.Identity`, both
  packages; spec 0152, ADR-0303) **[BREAKING]**. **Read this before the next `dotnet ef migrations add`**: the seven account tables leave
  the context's model, so EF Core writes a `DropTable` for each of them, and running that migration deletes the accounts. End EF Core's
  migrations in the same change, delete those calls, or keep the tables mapped yourself.

  | Before | Now |
  | --- | --- |
  | `AddElarionIdentity<TUser, TRole, TDbContext>()` | `AddElarionIdentity<TUser, TRole>().AddElarionPostgreSqlStores<TUser, TRole, TKey>()` (`Elarion.Identity`), which [takes over the tables](https://elarion.wimmesberger.dev/docs/capabilities/identity#moving-from-ef-core) and copies nothing |
  | the same, with accounts that stay on EF Core | `AddElarionIdentity<TUser, TRole>().AddEntityFrameworkStores<TDbContext>()`, Microsoft's package |
  | `[GenerateElarionIdentity<…>]`, `ApplyElarionIdentity<…>()` | nothing on the SQL session; on EF Core [this mapping of your own](https://elarion.wimmesberger.dev/docs/capabilities/entity-framework#accounts-of-aspnet-core-identity), which gives the tables the same names |
  | `AddElarionIdentityPeopleDirectory<…>()` | `AddElarionPostgreSqlIdentityPeopleDirectory()`; on EF Core an `IPeopleDirectory` of your own |
  | `AddElarionIdentityPrincipalDirectory<…>()`, `IdentityPrincipalDirectory` | `AddElarionPostgreSqlIdentityPrincipalDirectory<TKey>()`; on EF Core an [`IPrincipalDirectory<TKey>` of your own](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#the-principal-directory) |

  The tables of the old model are taken over in every shape it had: `Guid`, `string` and numbered keys, a schema, a prefix, and the
  `AspNet*` names of `SnakeCase = false`. The diagnostic `ELIDN001` is gone.
- **Change capture of EF Core entities** (`Elarion.Auditing.EntityFrameworkCore`, the package, with `[Audited]`, `[AuditIgnore]`,
  `AddElarionAuditChangeCapture<TDbContext>()` and `IAuditChangeContributor`; spec 0152, ADR-0303) **[BREAKING]**. **Nothing fails when
  you only delete the attributes: the audit records then lose their changed fields.** In each handler that needs them, load the row,
  and add what changed with `audit.AddChange(new AuditChange { … })`
  ([example](https://elarion.wimmesberger.dev/docs/concepts/auditing#usage)). The trail itself, `[Auditable]` and the table are unchanged.
- **Slim migration Designer files** (`Elarion.EntityFrameworkCore.Design`, the package, with `ELEFC003`, `ELEFC004`, `ELEFC005` and the
  properties `ElarionSlimMigrationDesigners`, `ElarionNewestMigrationDesignerFromSnapshot`, `ElarionWholeMigrationDesigners`; spec 0152,
  ADR-0303) **[BREAKING]**. Write schema changes as SQL scripts, for which there is no such file. An application that will still add EF
  Core migrations does this **before** the upgrade, on the version that has the package: set
  `ElarionNewestMigrationDesignerFromSnapshot` to `false` and add one more migration, so that the newest Designer file is whole again.
  Without the package nothing stops `dotnet ef migrations remove` from rebuilding the snapshot from a file without entities.
- **`HasElarionJsonStringArray()` and `ElarionValueComparers`** (`Elarion.EntityFrameworkCore`, spec 0152, ADR-0303) **[BREAKING]**. On
  SQLite, delete the call: EF Core maps a `string[]` to the same column with the same JSON. It refuses an empty string, which the
  method read as an empty array, so run `UPDATE … SET tags = '[]' WHERE tags = ''` once. On PostgreSQL EF Core's own mapping is
  `text[]`, another column type: keep the column with a value converter and comparer of your own, or change its type in a script. On the
  SQL session a `[SqlJson] string[]` property reads the old column.
- **The in-memory integration bus no longer follows a transaction outside the SQL session** (`Elarion`, spec 0152,
  ADR-0303) **[BREAKING]** for a host that named a context. Put that context on the session first, with `UseDbContext<T>` in place of
  `AddDbContext<T>`: an event published in a transaction of a context off the session is now delivered at once, also when that transaction
  rolls back. Then `AddElarionInMemoryEventBus<TContext>()` becomes `AddElarionInMemoryEventBus()`, and
  `AddElarionInMemoryIntegrationEventBus<TContext>()` becomes `AddElarionInMemoryIntegrationEventBus()`. The package no longer brings EF
  Core into an application that does not use it.
- **BREAKING: the placement and the snapshots of actors, and the package `Elarion.Actors.PostgreSql`** (`Elarion.Actors`,
  `Elarion.Generators`, spec 0157, ADR-0309). An actor is live memory of one process: `Get` answers the one of the process that asks,
  it keeps nothing, and it needs no database. The home, the shards and the snapshots did what a durable object, a role lease and a
  table do better, on any node. `Actor(Placement = …)` has nothing in its place: delete it. Write instead:

  | Removed | Write |
  | --- | --- |
  | `ActorPlacementMode.SingleHome` for an actor that decides something once | a [durable object](https://elarion.wimmesberger.dev/docs/capabilities/durable-objects), with its alarm for a deadline |
  | `SingleHome` for the one connection to another system | a hosted service that asks a role lease (`IRoleLease.IsHeld`) in every cycle and stops with `HoldEnded`; what it shall do is a message or a job with `Role` |
  | `SingleHome` for calls to another system one after the other per tenant or account | a [queue with that key](https://elarion.wimmesberger.dev/docs/capabilities/queues#one-at-a-time-per-key-and-order), in order |
  | `SingleHome` for one memory that people on every node change together, such as an auction | [one replica](https://elarion.wimmesberger.dev/docs/concepts/actors#one-memory-for-everybody) that the ingress sends these paths to |
  | `SingleHome` where a device or a browser finds its state | a row, and a [client call](https://elarion.wimmesberger.dev/docs/capabilities/connections#on-several-nodes) for what only the open connection can answer |
  | `SingleHome` for live values | [live values on every node](https://elarion.wimmesberger.dev/docs/capabilities/events/streams#live-values-on-every-node) |
  | `ActorPlacementMode.VirtualShards`, `ActorVirtualShard`, `IActorPlacementResolver` with `ActorPlacementResolution`, `AddElarionPostgreSqlActorSharding` with `PostgreSqlActorShardingOptions`, `ELACT013` | work per key in a [queue](https://elarion.wimmesberger.dev/docs/capabilities/queues) or a journal, which spreads over the nodes by itself; for live memory larger than one node, Orleans, Akka.NET or Proto.Actor |
  | `IActorHomeLease`, `AddElarionActorHome`, `AddElarionPostgreSqlActorHome` | `AddElarionPostgreSqlRoleLease` with a role of your own |
  | `ActorNotHomedException` | nothing: a call never fails because of the node it is made on |
  | `IActorState<TState>`, `AddElarionPostgreSqlActorSnapshots`, `IActorSnapshotStore` with `ActorSnapshot`, `ActorSnapshotKey`, `ActorSnapshotConcurrencyException` and `ActorStateFactory` | state that must not be lost: a durable object or a row in a handler; a warm start: a row the actor [loads in `OnActivateAsync`](https://elarion.wimmesberger.dev/docs/concepts/actors/runtime#begin-warm-from-a-row) |
  | `IActorStateReader`, `ActorStateReader` | a query of that table, or a `[ReadsOnly]` method of the durable object |
  | the metric `actor.snapshot.conflicts` | nothing: there are no snapshots to conflict |

  Gone with them, from 0.5: `[GenerateElarionActorSnapshots]`, `UseElarionActorSnapshots()`, `ActorSnapshotEntity` and `ELASN001`.

  A durable object takes the type of its key at run time: `IDurableObjects.Get` with a key of another type throws, where the facade of
  an actor did not compile.

  **What to do with the snapshots you have:** stop the former version first, because it goes on writing them. Then copy them into a
  table of your own in a migration, once per actor. A `state` you map with `[SqlJson]` reads what the snapshot held. The migration asks
  whether the old table is there, because a new database never had it:

  ```sql
  CREATE TABLE escalations (order_id uuid PRIMARY KEY, state jsonb NOT NULL);
  DO $$ BEGIN
    IF to_regclass('elarion_actor_snapshots') IS NOT NULL THEN
      INSERT INTO escalations (order_id, state)
      SELECT actor_key::uuid, state FROM elarion_actor_snapshots WHERE actor_name = 'OrderEscalation';
    END IF;
  END $$;
  ```

  - **When a durable object takes over,** it knows nothing of that table, and a deadline in the state wakes nobody. Read the rows once,
    in a command you run after the deployment, and call the object for each with a method that takes the state and sets its alarm.
  - **Under a store per tenant** the snapshots are in the catalog, which a tenant's migration does not see, and an object belongs to the
    tenant that calls it. Let that command read the catalog and call the object, or write the row, inside the scope of the right tenant.

  Drop the two tables when everything is copied. Until then they are in nobody's way, and a migration run ignores the history of a
  package that is gone:

  ```sql
  DROP TABLE IF EXISTS elarion_actor_snapshots;
  DROP TABLE IF EXISTS elarion_actor_schema_history;
  ```
- **BREAKING: the proxies to the holder of a role, the addresses of nodes and the partitions of roles** (`Elarion.AspNetCore`,
  `Elarion.Abstractions`, `Elarion.Sql.PostgreSql`, spec 0157, ADR-0310). They existed for the home of an actor. A role lease
  elects one process and says whether this one holds the role (`IsHeld`), a job and a message with a `Role` run there, and nothing of
  that changes. Write instead:

  | Removed | Write |
  | --- | --- |
  | `UseElarionRoleHolderProxy` | a rule of the ingress that asks each node with [an endpoint of yours](https://elarion.wimmesberger.dev/docs/capabilities/coordination#a-request-only-the-holder-can-answer); for a command, a message or a job with `Role` |
  | `UseElarionPartitionHolderProxy` | nothing in the application: work per key spreads over the nodes in a [queue](https://elarion.wimmesberger.dev/docs/capabilities/queues) or a journal, and a client on another node is asked with a [client call](https://elarion.wimmesberger.dev/docs/capabilities/connections#on-several-nodes) |
  | `AddElarionInstanceAddress`, `IInstanceAddressProvider`, `RoleLeaseOptions.AdvertisedAddress`, `IRoleLease.CurrentHolderAddress` | nothing: no part of Elarion calls another node. `CurrentHolder` still names the holder for logs |
  | `AddElarionPostgreSqlRolePartition` with `RolePartitionOptions`, `GetPartitionRole`, `IRolePartition`, `RolePartitionTarget`, `RolePartitionHash` | one `AddElarionPostgreSqlRoleLease` per role, for the handful an application has; for one owner per device or account, [a loop and a hash](https://elarion.wimmesberger.dev/docs/capabilities/coordination#one-owner-per-key) |

  Version 2 of the migration stream `Elarion.Coordination` drops the column `address` of `elarion_role_leases` and keeps the rows. **No
  node of the former version can take or renew a role after that.** The first new node that tries has it, by default 40 seconds after the
  migration at the latest. So run the migration with the rollout and not long before it: until a new node runs, no role has a holder, and
  the messages and jobs of a role wait. Going back to the former version is
  [refused](https://elarion.wimmesberger.dev/docs/capabilities/migrations#a-downgrade-is-refused), as after every new step.
- **BREAKING: leased work rows** (`Elarion.EntityFrameworkCore.LeasedWork`, ADR-0275). A queue of `Elarion.Queues` claims,
  leases, retries and gives up, on every database and without EF Core. Write instead:
  - The table's row to work on: a `[Queue("…")]` record with its id, sent in the transaction that stores the row; the worker's
    body: an `IHandler<T>`, with `[NoTransaction]` where it calls another system.
  - `Exhausted` with `GiveUp`: `[ConsumeQueue(MaxAttempts = …)]` and an `IHandler<DeadMessage<T>>`.
  - `BringForwardAsync`: `Key` with `OneWaiting.Keep`, and `IQueue<T>.BringForwardAsync(key)`; a recurring row sends its next
    run in the transaction of this one. See [Queues](docs/capabilities/queues.mdx).

  Let the old worker empty the table first, or send a message for each row that is left.
- **BREAKING: the transactional outbox** (`Elarion.Messaging.Outbox`, specs 0104 and 0127, ADR-0275).
  `Elarion.Messaging.Journals` keeps and delivers integration events now (see Changed). Before the upgrade, stop what publishes, keep the delivery running and wait until
  `SELECT count(*) FROM elarion_outbox_messages WHERE processed_on_utc IS NULL` answers `0`: a row that is left is
  delivered by nothing afterwards. Then reference `Elarion.Messaging.Journals` in place of `Elarion.Messaging.Outbox` and remove
  `AddElarionOutbox` with its options and the section `Outbox`. Write instead:
  - `RunDeliveryWorker = false`: `Elarion:Queues:RunWorker` set to `false`, or `Elarion:Queues:ByName:events:PerNode` set to
    `0` for the deliveries alone.
  - The attempts and delays of the options: those of queues, ten attempts.
  - The instruments `messaging.delivery.count` and `messaging.delivery.duration`: those of the meters `Elarion.Queues` and `Elarion.Journals`.

  Drop `elarion_outbox_messages` and `elarion_outbox_schema_history` when no older version runs any more.
- **BREAKING: `[ScheduledJob]` and the in-memory scheduler** (`Elarion.Abstractions`, `Elarion`,
  `Elarion.Scheduling.PostgreSql`, spec 0069 FR-032 to FR-036, ADR-0221). Recurring work is now one of two things, and
  [Work that runs later](docs/concepts/background-work.mdx) says which: work the application does once, whatever the
  number of nodes, is a command handler with `[Job]` and `[Schedule]`, a durable job that survives a crash; work each
  process does for itself is a method with `[NodeTimer]`. Removed: `IJobScheduler`, `IJobSchedulerInspector`,
  `IScheduledJobContext`, `IScheduledOccurrenceCoordinator`, `JobPlacement`, `ScheduledJobOverlap`,
  `ScheduledJobMisfirePolicy`, `ScheduledJobDescriptor`, `ScheduledJobReference`, `ScheduledJobSchedule`,
  `ScheduledJobRunStatus`, `ScheduledJobScheduleKind`, `ResolvedSchedule`, `SchedulerOptions` with the configuration
  section `Scheduler`, `SchedulerSnapshot`, `SchedulerTelemetry` (source and meter `Elarion.Scheduling`),
  `AddElarionScheduler`, the generated job references and the module hook `AddScheduledJobs`,
  `ElarionCapability.Scheduling` (its value 7 is not reused, and the other members keep theirs),
  `AdvisoryLockKey.Scopes.SchedulerJob`, the diagnostics `ELSG004` and `ELSG007` to `ELSG010`, and the package
  `Elarion.Scheduling.PostgreSql` with `AddElarionPostgreSqlSchedulerClaims()` and the migration stream
  `Elarion.Scheduling`. `ScheduledJobAttribute` is removed with them: a use no longer compiles, and the table below
  says what to write instead. `[Resilient]` applies to classes only, since nothing reads it on a method
  any more.

  | Before | Now |
  | --- | --- |
  | `[ScheduledJob]` on a method, run by one node per cluster | a command handler with `[Job]` and `[Schedule]` |
  | `Placement = EveryNode` | `[NodeTimer]` on the method |
  | `Cron`, `TimeZone` | `[Schedule(Cron = …, TimeZone = …)]`; `Cron = "-"` becomes `Enabled = "false"` |
  | `FixedRate`, `FixedDelay` | `[Schedule(Every = …)]`, at least ten seconds, or the timer's interval |
  | `Group = "mailbox"` | `[JobKey("mailbox")]` on both jobs |
  | `Overlap`, `MisfirePolicy`, `MaxConcurrentRuns` | gone, the rules are fixed: one run at a time, at most one waiting, and the times missed during a downtime lead to one run |
  | `[Resilient]` on the method | `[Job(Retry = …)]`: each retry is a later run |
  | `IScheduledJobContext` | `IJobContext`; the planned time is `PlannedFor` |
  | `IJobSchedulerInspector.GetSnapshot`, `CancelRunAsync`, the job references | `ISchedules` (`ListAsync`, `PauseAsync`, `ResumeAsync`, `RunNowAsync`) and `IJobs` for the runs |
  | `Scheduler:Enabled = false` on a node | `Elarion:Queues:RunWorker = false`; a node timer has its own `Enabled` |
  | `Scheduler:MaxConcurrentExecutions` | `Elarion:Queues:MaxConcurrency`, or a queue's limit |
  | polling a table for work every few seconds | a `[Job]` enqueued by whoever writes the row |
  | `InitialDelay` alone, once after the start | a hosted service |
  | a loop with one transaction per row (`RunEachInTransactionAsync`) | a job per row with `[JobKey]` and `WhenWaiting.Keep`, or `[NoTransaction]` on the job that keeps the loop |
  | a loop across tenants (`ITenantLoop`) under a store per tenant | nothing: the schedule runs once in each tenant. Work of the whole application is `[OwnStore]` with `ITenantJobs.EnqueueInEachAsync` |

  A job a schedule starts is a command handler, so it runs in the command's transaction unless it declares `[NoTransaction]`,
  and its command has no required member. A schedule needs the job store, which a host with a SQL database and
  `Elarion.Jobs` has; a host without a database keeps node timers only. To upgrade: remove the package reference and
  the call `AddElarionPostgreSqlSchedulerClaims()`, and remove `SchedulerTelemetry` from the OpenTelemetry
  registration (add `JobTelemetry`, `QueueTelemetry` and `NodeTimerTelemetry`). The table `elarion_scheduler_claims` and its history
  table `elarion_scheduler_schema_history` are no longer read or written, and no migration drops them; drop them when
  the last node runs the new version. In `elarion-composition.json`, still format 1, `jobs` now lists every durable
  job, where it listed the scheduled methods, and the new `schedules` and `nodeTimers` list the jobs a schedule starts
  and the node timers. The pages under `capabilities/scheduling` became
  [Schedules and node timers](docs/capabilities/schedules-and-timers.mdx).
- **BREAKING: one-off jobs of the in-memory scheduler** (`Elarion.Abstractions`, `Elarion`, spec 0068 FR-050,
  ADR-0221): `IJobScheduler.EnqueueAsync`, `ScheduleAsync` and `CancelJobAsync`, `IScheduledJob<TPayload>`,
  `ScheduledJobOptions`, `ScheduledJobResilienceMode` (deferred retry), `ScheduledJobRunHandle`, `ScheduledJobState`,
  `ScheduledJobLifecycleStatus`, `IJobSchedulerInspector.GetJob`, `IScheduledJobContext.IsRuntimeScheduled`, the
  setting `Scheduler:MaxRetainedCompletedJobs` and the diagnostics `ELSG005` and `ELSG006`. Such a job lived in memory
  and was lost with the process. It becomes a [durable job](docs/capabilities/jobs.mdx) in two steps: the payload
  becomes a command (`public sealed record Command(Guid InvoiceId) : ICommand`), and the job class becomes its handler
  with `[Job("name")]`, where `ExecuteAsync(payload, context, ct)` turns into `HandleAsync(command, ct)` and answers a
  `Result`. The caller replaces `scheduler.EnqueueAsync<TJob, TPayload>(payload, options, ct)` with
  `jobs.EnqueueAsync(command, ct)`, inside its handler and without `IAfterCommit`, since the job commits with the
  caller's writes. A resilience policy that was passed in `ScheduledJobOptions` goes to `[Job(Retry = …)]`, a delay to
  `JobOptions.Delay` or `DueAt`, and `GetJob` and `CancelJobAsync` to `IJobs.GetAsync` and `CancelAsync`. The rest of
  the in-memory scheduler goes with `[ScheduledJob]` (the entry above).
- **BREAKING: `Elarion.BulkOperations.PostgreSql`, `UseElarionPostgreSqlBulkOperations()`, `BulkInsertOptions`,
  `BulkInsertConflictBehavior` and `IBulkInsertProvider`** (`Elarion.EntityFrameworkCore.BulkOperations`, ADR-0249):
  the bulk verbs need no provider and no registration; see the bulk verbs entry under Changed for the replacements.
- **BREAKING: JSON-RPC over HTTP** (`Elarion.AspNetCore`, `Elarion.JsonRpc`, ADR-0161): `MapElarionJsonRpc`,
  `AddElarionJsonRpc`, `JsonRpcOptions`, the batch, `MaxBatchSize`, `IBatchExecutionStrategy`, the key at
  `params._meta.idempotencyKey` on HTTP, and the client's `batch`. A caller of `POST /rpc` moves to
  `POST /rpc/{operation}` with the request as the body, the `Idempotency-Key` header and problem details. MCP keeps
  JSON-RPC as its format; `JsonRpcDispatcher` (`AddElarionJsonRpcDispatcher`) stays for a transport of the host's own.
- **BREAKING: `[assembly: UseElarion]`, the `[Generate…]` triggers it covered (`GenerateActors`,
  `GenerateClientEventTopics`, `GenerateEventConsumers`, `GenerateFeatureFlags`, `GenerateModuleAuthorizationPolicies`,
  `GenerateModuleHandlers`, `GenerateModuleServices`, `GeneratePermissionCatalog`, `GenerateResiliencePolicies`,
  `GenerateScheduledJobs`, `GenerateVariantCatalog`, `GenerateSettingDefinitionCatalog`),
  `[assembly: GenerateModuleBootstrapper]` and `[GenerateKernelServiceRegistration]`** (ADR-0152), with `ELSG021`,
  `ELSG022` and `ELSG023`. Also removed: `AddElarionCurrentUser`, `UseElarionCurrentUser`, `AddElarionHandlerDispatcher`,
  `AddElarionJsonRpc(registerHandlers)`, `AddElarionJsonRpcDispatcher(delegate)`, `AddElarionMcp(metadata,
  registerHandlers, …)` and the generated `Add{Assembly}ResiliencePolicies`; `RegisterHandlers`, `GetMcpMetadata`,
  `GetClientCapabilityManifest` and `MapElarionEndpoints` are internal to the bootstrapper. See the composition-entry
  entry under Changed.
- **BREAKING: `[ElarionAuthorizationDefaults]`** (ADR-0141). Its effect, an authenticated caller by default, is part
  of the new default; delete the attribute.
- **BREAKING: `[DecoratorList]` (`DecoratorListAttribute`) and `TransactionDecorator.AppliesTo`** (ADR-0146). The pipeline is
  no longer declared by a list; see the pipeline entry under Changed.
- **BREAKING: `[TransactionIsolation]` (`TransactionIsolationAttribute`)** (ADR-0147). Use `[Transaction(level)]`;
  see the `[Transaction]` entry under Changed.

### Fixed
- **Work keeps its trace without a trace listener** (`Elarion`, `Elarion.Workflows`, spec 0167). A consumer of the in-memory event bus and an
  advance of a workflow after a wait ran outside the trace of the publisher, or of the run's start, on a host that records no telemetry, so
  a `traceparent` they passed on was a new one. Both restore it now, as queues and journals do.

- **A host with agents and no agent runtime is told so at start** (`Elarion.Agents`). It failed with the container's "Unable to resolve
  service for type 'IAgentRuntime'" instead of the sentence that names `Elarion.Agents.Copilot`.

- **`Checkbox` shows "some" apart from "all"** (`@swimmesberger/elarion-ui`). The box for all rows of a `DataTable` had the same tick
  when only some rows were selected. It shows a line now.
- **A model cannot answer a decision that is the user's** (`Elarion.Agents`, spec 0058, FR-009). A model that put `decisions` into its
  tool call answered the operation's `[RequiresDecision]` itself: no `elarion:decision` interrupt was raised, and under an
  `IAgentApprovalPolicy` that runs the call without asking nobody saw it. Such an answer is now dropped before the policy, the approval and the
  operation see the call, and an agent's tool schema no longer offers the member. MCP tools are unchanged: there the caller
  may answer. See [Approvals](https://elarion.wimmesberger.dev/docs/capabilities/agents#approvals).
- **An agent's approved call writes what the user approved** (`Elarion.Agents`, spec 0058, FR-007). When the model set `preview` on a previewable
  command itself, the user was asked, and the approved call was a second preview: it wrote nothing and reported success. The model
  now reads the preview, and nobody is asked until it calls the command to write.
- **An agent previews and commits under the application's JSON names** (`Elarion.Agents`, spec 0058, FR-007). The agent asked for a preview as
  `preview` and looked for `previewFingerprint`, whatever the JSON options say. With `PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower` an
  approved call was committed without the fingerprint, so a command whose outcome had changed since the preview was written all the same. Where the
  request reads `Preview` under another name (`[JsonPropertyName]`, or options that are case-sensitive and not camel case), the preview
  itself wrote before the user was asked. The names now come from the serializer, also for the user's answer to a decision. A command
  whose preview members are not in its JSON (`[JsonIgnore]`) is no longer previewable for an agent: it asks first, like any command.
- **A type that a migration creates can be used without a restart** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  spec 0166, ADR-0319). A host that had connected before its migration ran `CREATE EXTENSION citext`, `CREATE EXTENSION
  vector` or `CREATE TYPE … AS ENUM` could not write a parameter of that type until it started again. The data source now reads the
  database's types again after the migrations, also on a host that waited for another one, and so does the data source of a tenant's store. An
  own `IMigrationDatabase` can do the same in the new `RefreshAsync`, which does nothing by default. See
  [Types a migration creates](https://elarion.wimmesberger.dev/docs/capabilities/migrations#types-a-migration-creates).
- **Cancelling a workflow run with undo takes back the step that ran meanwhile** (`Elarion.Workflows`, spec 0083, FR-028). A cancel stops
  the `CancellationToken` of a `[NoTransaction]` step that runs. When its handler answered all the same, the answer was not recorded, so
  the undo of a step that had already changed another system never ran. The answer is recorded now and its undo runs. The run also ends
  `Cancelled` when the cancel came during its last step; it could end `Succeeded` or `Failed` when the step was not told in time. A
  handler that stops with the token, by an `OperationCanceledException`, still leaves no record and is not taken back. See
  [Taking steps back and cancelling](https://elarion.wimmesberger.dev/docs/capabilities/workflows#taking-steps-back-and-cancelling).
- **The browser's own parts follow the dark theme** (`@swimmesberger/elarion-ui`). `theme.css` sets `color-scheme`, light by default and dark
  under `.dark`. The icon of a date field was black on a dark page, and scroll bars and the lists of native selects stayed light. An
  application that wants another scheme sets `color-scheme` in its own stylesheet, which wins.
- **A refused settings write answers its error over HTTP** (`Elarion.Settings`). A handler that returned the error of a pinned setting or of a
  version conflict from `ISettingsManager` answered 500 in a host without reflection-based JSON, because nothing had the metadata of the
  error's data, `SettingWriteFailure`. The package brings it now; a line for it in a JSON context of your own can go.
- **A device's audit entries include its cancelled commands** (`Elarion.Devices`, spec 0164). The entry of `devices.commands.cancel` had the
  device's id under the resource `devices.commands`, so neither the device's entries nor the command's had it. It now names the command, with
  the device as its parent; the detail `commandId` is gone.
- **A module's start page with a query has one address** (`@swimmesberger/elarion-contributions`). `~/?day=1` resolved to `/hours/?day=1`
  where `~/` resolves to `/hours`; it is `/hours?day=1` now.
- **Under a store per tenant, a call in no tenant is recorded in the audit trail** (`Elarion.Auditing`, ADR-0318). The
  trail had no store to write to: a command without a transaction, such as `jobs.retryMany`, did its work and then answered with an
  error. Such a call is now recorded in the tenant catalog, in `elarion_catalog_audit_log`, where retention and sealing run too, and so is
  a call that fails or is refused in a tenant nobody provisioned or a suspended one, which left no record either; the
  migration streams `Elarion.Auditing.Catalog` and, in a host that seals, `Elarion.Auditing.Sealing.Catalog` add the tables. A host
  that registers the trail without `AddElarion` registers it after the tenant stores. See
  [Auditing](https://elarion.wimmesberger.dev/docs/concepts/auditing).
- **A change of many jobs whose caller goes away is recorded** (`Elarion.Jobs`, spec 0165). `jobs.retryMany`, `jobs.cancelMany` and
  `jobs.deadMessages.retryMany` had changed up to 1,000 jobs when the connection of the caller ended, and the audit trail held nothing.
  They now finish the job they are at, stop, and are recorded with the counts so far and the detail `interrupted`. One that fails on the
  way has the counts in the record of the failure.
- **Under a store per tenant, a command in no tenant runs when it needs no tenant's store** (`Elarion.Sql`, ADR-0160). Every command begins a unit of work, which asked for a tenant's database first: an operator
  without a tenant could not block a device or cancel a job of the application, although neither is in a tenant's store. The unit of
  work of such a command now holds no transaction. A statement on `ISqlSession` is refused as before, also after the command entered a
  tenant itself, and a preview is refused with `preview.unsupported`. An `ISqlDatabase` of your own that routes per scope may
  answer `HasDataSource`; the default is `true`. See
  [Tenant stores](https://elarion.wimmesberger.dev/docs/capabilities/tenant-stores).
- **`CREATE INDEX CONCURRENTLY` in a migration no longer ends one of two nodes that start together**
  (`Elarion.Sql.PostgreSql`). A node that waited for the migration lock did so in one statement, whose snapshot the index build of
  the other node waits for: PostgreSQL ended one of the two with "deadlock detected", and that node did not start. A waiting node now
  asks for the lock five times a second. A wait that `MigrationOptions.LockTimeout` limits ends with a `MigrationException` that names
  the option, no longer with the driver's timeout.
- **Creating and dropping a database has no command timeout** (`Elarion.Sql.PostgreSql`). Provisioning, resetting and erasing a
  tenant's store, `db reset` and the throwaway database of the `db` commands ended after Npgsql's 30 seconds, or the
  `Command Timeout` of the connection string. A busy server can need longer, and a drop cancelled halfway leaves a database that
  PostgreSQL refuses to connect to (`cannot connect to invalid database`). Erase or reset such a tenant again to drop it.
- **A node that starts anew calls no journal consumer for nothing** (`Elarion.Journals`, spec 0113). A node whose lease on its consumers
  ended registers anew. When that happened between the look for new entries and the call, the consumer ran under the new registration for
  entries that the old one still had. The position could not move, a transaction of the call was rolled back, and the entries came again. What a
  `[NoTransaction]` consumer had done outside of one was done twice.
- **A node that starts anew calls no job or message handler for nothing** (`Elarion.Queues`, `Elarion.Jobs`). A node whose lease on its
  messages ended registers anew. When that happened while it claimed messages, their calls ran under the new registration, but the old one
  still had them. No end could be written, a transaction of the call was rolled back, and the messages ran again as those of a lost worker,
  or ended as interrupted where they are not to run again. Such messages now wait again before any call, with no attempt used up.
- **A call that ends after its node lost it leaves the next call of the message alone** (`Elarion.Queues`, `Elarion.Jobs`). When a handler
  went on after its token was cancelled, and the same node had taken the message over meanwhile, the end of the first call made the node
  forget the second one. It gave the message back while the handler ran, so the message ran twice at once, and cancelling the job did not
  reach the handler.
- **A device can be called as soon as it has the answer to its hello** (`Elarion.Devices.AspNetCore`, spec 0133). The link took calls only
  after the send of the answer had ended, so a call in that moment was answered `client.not_connected`. It is taken now and goes out
  after the answer.
- **The log and the stored error of work that cannot be read have nothing of its content** (`Elarion.Queues`, `Elarion.Jobs`,
  `Elarion.Journals`, `Elarion.Messaging.Journals`, `Elarion.DurableObjects`, `Elarion.Workflows`, ADR-0315). They held the message of the
  serializer, in which a converter or a constructor may quote the value.
- **A host that stops while its database is away ends quietly** (`Elarion.Queues`, `Elarion.Journals`, `Elarion.Connections`). When a
  connection failed just after the stop began, the worker of the queues or journals, or the clean-up of client calls, reported it as its
  own failure, and `Host.StopAsync` threw it. It is logged at debug level now.
- **Jobs and messages that end together on SQLite do not wait on each other** (`Elarion.Queues`, `Elarion.Jobs`). Each end asked
  for the file by itself, and the driver tries a busy file again only after 150 milliseconds. So 24 jobs that ended at once took
  one to three seconds, although each needs the file for about a millisecond. The ends of one process now ask one after the other. Nothing
  changes on PostgreSQL.
- **One client command, device command or taken message is found by its key** (`Elarion.ClientCommands`, `Elarion.Devices`,
  `Elarion.Queues`). While PostgreSQL had no statistics of their tables yet, as after the first burst of commands, taking, reporting or
  reading one command could read every command of the queue, and extending or ending one message that a consumer outside the application
  had could read every message that ran. Each now reads that one row. Nothing to change in an application.
- **`db status` compares a table that a context excludes from its migrations only in the columns the context maps**
  (`Elarion.Sql`, `Elarion.EntityFrameworkCore`, spec 0152). An entity that refers to a user maps the key and perhaps a
  name of the accounts' table, with `ExcludeFromMigrations()`, and the command failed with a line for every other column. A mapped column
  that is missing or has another type is reported as before. `SchemaTable.MappedInPart` says it in the description of a model.
- **An actor and a durable object get a service by its key** (`Elarion.Generators`, ADR-0323). `[FromKeyedServices("printer")] IRoleLease` in
  the constructor compiled, but the generated code asked for the service without its key and the first call threw. A constructor
  parameter with the default `null` is now optional: it is `null` when the service is not registered, where the first call threw before.
- **A host on SQLite stops after the grace of its workers** (`Elarion.Queues`, `Elarion.Journals`, spec 0068). While a handler of a queue
  held the database file in its transaction, the worker of the journals waited for that file in its stop, and only then the handler was
  cancelled: 30 to 60 seconds after the host began to stop, or never when a call of a journal waited for the file as well. Now both workers
  begin their `ShutdownGrace` at once. PostgreSQL is as before.
- **An actor declared as a record** (`Elarion.Generators`, spec 0157): `[Actor]` on a `record` got no facade, no registration and no
  diagnostic. It is an actor like any other class now, and `[ConsumeEvent]` in it fails the build too (`ELACT014`).
- **A webhook receiver with a former name answers `503` after five seconds again** (`Elarion.WebhookReceivers.AspNetCore`, spec 0160).
  While another call with the same id was not done, a receiver with `Aliases` waited for it without a limit of its own, and the driver
  ended the wait after 30 seconds. Senders give up before that.
- **`db dump` leaves out the functions, sequences and types that another stream created, not only its tables** (`Elarion.Migrations`,
  `Elarion.Sql.PostgreSql`). On PostgreSQL, the baseline script of an application with `Elarion.Queues` or
  `Elarion.Blobs.PostgreSql` also created the functions and the sequence of the queue and the sequence of the blob contents. A new
  database runs the streams of those packages first, so the script failed there with "already exists". Write a script that
  has them again with `db dump`, or delete those statements from it; databases that exist never run it. A custom
  `IMigrationDatabaseTools` names such objects with `DescribeObjectsAsync` and gets the ones to leave out in
  `SchemaDumpOptions.ExcludedObjects`.
- **`db dump --stream <name>` writes everything the stream created** (`Elarion.Migrations`, `Elarion.Sql.PostgreSql`). For a stream that
  shares the application's schema, such as the one of `Elarion.Queues`, the script on PostgreSQL held its tables without its functions,
  types and free sequences, and failed at the first trigger that calls one. **[BREAKING]** for a custom `IMigrationDatabaseTools`:
  `SchemaDumpOptions.Tables` is gone. Write everything but what `ExcludedSchemas`, `ExcludedTables` and `ExcludedObjects` name.
- **`db dump` keeps what a stream put on tables of other streams** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`, `Elarion.Sql.Sqlite`). An
  index, a trigger, a column or a constraint that the application had put on a table of the queue or of a module was missing from its
  baseline script, and the command did not say so. The other way round, `db dump --stream <name>` wrote what the application had put on
  the stream's tables, and the application's own step then failed on a new database with "already exists". Write such a script again
  with `db dump`; databases that exist never run it. **[BREAKING]** for a custom `IMigrationDatabaseTools`: `DescribeObjectsAsync` takes
  the options of the dump, names every entry of it, tables and indexes included, and has no default. A table in `ExcludedObjects` goes
  alone, one in `ExcludedTables` with everything on it.
- **The export of the schema takes a relative path from the project** (`Elarion.AspNetCore.SchemaGeneration`). A build that was started
  in another folder, as the build of a solution is, wrote `rpc-schema.json` and the OpenAPI documents into the `obj` of that folder when
  their path was relative, which the default is. An `ElarionSchemaOutputPath` relative to the folder of the solution is now relative to
  the project: start it with `$(SolutionDir)`, or write it from the project.
- **The document of an HTTP API says where the idempotency key is required** (`Elarion.AspNetCore.OpenApi`). It called the
  `Idempotency-Key` header optional at each `[Idempotent]` operation, also where the server refuses a call without the key, so an
  outsider found out with the first call. The header is `required` there now. It stays optional for `KeyRequired = false`, for a request
  that carries the key itself, and in the application's own document. A client generated from the document of an HTTP API asks for the
  header at such a call. See [Idempotency parity](https://elarion.wimmesberger.dev/docs/capabilities/transports/openapi#idempotency-parity).
- **`ElarionTestFixture.ResetAsync` no longer fails with `40P01: deadlock detected`** (`Elarion.Sql.PostgreSql`). The reset locks the tables by
  name, and the host under test may write the same ones in another order at that moment: at its start it stores the consumers of its
  journals in the background, also with its worker off. When the database ended the reset to resolve that, the test failed in its first
  line. The reset begins again now, up to five times. The same holds for `TenantStoreTestFixture`.
- **An event is delivered at once after `ElarionTestFixture.ResetAsync` under a running journal worker** (`Elarion.Journals`). When
  the reset met the renewal of the worker's lease, the node registered itself twice and gave half of its slices to the
  registration it did not use, so entries of those waited until that lease ended, 30 seconds by default. Only tests that reset
  the database of a running host were affected; no package empties these tables in an application.
- **A node that cannot renew its lease stops its runs before another node may take them over** (`Elarion.Queues`,
  `Elarion.Journals`, on PostgreSQL). It cancelled the tokens of its running handlers at the moment its lease ended, which is
  when another node may start the same work, so a handler without a transaction could still run for a moment beside its
  second run. It now cancels them when nine tenths of the lease are over: after 27 of the 30 seconds of
  `Elarion:Queues:LeaseDuration` and `Elarion:Journals:LeaseDuration`. Nothing changes in application code.
- **On SQLite, a busy node no longer takes a living one for dead** (`Elarion.Queues`, `Elarion.Jobs`). The renewal of a
  worker's lease waits for the file's one writer in no order, so beside handlers that wrote one after the other it could
  come later than the lease lasts. Other nodes, and even the node itself, then took its running messages over: they ran
  again, and after three times a job ended as `Interrupted`, without its effect, though no process had died. Each claim and
  each end of a message now renews the lease too, and a node starts nothing while another one misses its renewals, until
  that one renewed or had the file to itself for a second. So the other nodes pause for a moment after a process died. What
  a handler wrote in its transaction still took effect at most once. PostgreSQL was not affected.
- **On SQLite, nodes that share a journal's consumers no longer take each other's slices while both live**
  (`Elarion.Journals`). It had the same cause as in the queue: calls were rolled back and ran again, and the entries after
  them ran one by one for a while. A node now lets one that misses its renewals have the file here too. PostgreSQL was not
  affected.
- **Many downloads at once no longer block each other on the connection pool** (`Elarion.Blobs.PostgreSql`). Outside a unit
  of work, `OpenReadAsync` read the metadata on the scope's SQL session, which kept that connection, and then waited for a
  second one for the content. As many downloads at once as the pool has connections waited for each other until Npgsql
  timed out. The metadata and the content are now read on the one connection the download owns, and `GetMetadataAsync`
  returns the connection it takes unless the session has one open already. Reads inside a unit of work are unchanged. A
  scope whose own statements opened the session's connection still holds that one too.
- **A declared query without parameters no longer stops the SQL generator** (`Elarion.Sql`). A `[SqlQuery]` method without
  any parameter made the generator fail with `CS8785`, and with it every record's mapper. It is a valid declaration now.
- **Enums and SQL records whose names read alike no longer break the build** (`Elarion.Sql`): two enums stored as text
  such as `Unit.Kind` and `UnitKind` got one generated method for both (`CS0111`). A `[SqlRecord]` in a namespace with an
  escaped name, such as `App.@event`, or two such as `App.A_B.Row` and `App.A.B_Row`, stopped the SQL generator, and every
  mapper of the project with it. Nothing changes in application code.
- **An `[HttpEndpoint]` whose response is an interface, a number or an enum answered `204` and dropped the value**
  (`Elarion.Generators`): the generator took a response type without public properties of its own for one without a value,
  which `IReadOnlyList<T>`, `IEnumerable<T>`, `int`, `bool`, an enum and a type with its own `[JsonConverter]` are not.
  Such an endpoint answers `200` with the value now, as the operation wire always did, and the OpenAPI document and the
  generated client say so. `204` stays for `Unit` and for a class or record without properties. Rebuild a module's
  assembly to correct the endpoints it declares.
- **Many waiting jobs no longer slow the job worker down on PostgreSQL** (`Elarion.Jobs`, spec 0068). The planner
  charged the read a poll makes before it claims for every waiting job, so above some 12,000 of them the estimate passed
  `jit_above_cost`, and PostgreSQL compiled the statement at every poll: 30 to 250 ms for a read of a fraction of a
  millisecond. With ten nodes and handlers that do nothing, 40,000 waiting jobs now drain at 3,950 to 3,982 per second
  instead of 2,391 to 2,418, the rate of 10,000. The read now looks at one queue after the other, in the order of the
  due times, and its estimate no longer depends on the backlog. The backlog of a paused or held queue is no longer
  scanned either. What to do: nothing; an application that set `jit = off` for this may take it back.
- **Collecting many large expired blobs or uploads no longer runs in one long transaction** (`Elarion.Blobs.PostgreSql`). A
  garbage collection batch, 500 blobs or 200 uploads by default, was one statement, so a sweep that was stopped lost all
  its work. A batch is now deleted in parts of up to 64 MiB of content, each in its own transaction, and what a part
  deleted stays deleted. Batches of small blobs still take one transaction, and `BatchSize` means what it did.
- **Deleting or replacing a very large PostgreSQL blob no longer fails after 30 seconds** (`Elarion.Blobs.PostgreSql`). The
  statements that delete content or hand it over take longer the more there is, but ran under the command timeout of the
  connection string, 30 seconds by default. A large blob could then not be deleted or replaced, and several medium ones
  in one batch stopped the garbage collection of expired blobs and uploads at every sweep. They have no timeout now, as a
  copy already had none, and the caller's cancellation token ends them. Without a deadline on that token, such a statement
  also waits as long as another transaction holds the blob. Every other statement keeps the timeout.
- **`[RequireResource]` on an `[AllowAnonymous]` operation is a build error** (`Elarion.Generators`, spec 0086
  FR-040) **[BREAKING]**. An anonymous operation gets no authorization check, so its resource rule was never evaluated,
  and nothing said so. A resource rule needs a user, so the pair is now `ELAUTH020`, carried or inherited, on a handler
  and on a stream handler. What users must do: remove `[AllowAnonymous]` so the operation requires a user, or check the
  record in the handler and remove `[RequireResource]`. See
  [A resource rule holds on every call](https://elarion.wimmesberger.dev/docs/concepts/authorization#a-resource-rule-holds-on-every-call).
- **An authorization decorator with nothing to decide refuses the caller** (`Elarion`, spec 0086). An
  `AuthorizationDecorator` or `StreamAuthorizationDecorator` built with no operation permission, on a handler that
  declares no requirement and with no resource rule, admitted every caller and ran the handler as the application. The
  generator never builds one, but both types are public, and one built by hand on a handler without attributes was a way
  in for everyone. It now answers `forbidden` before the handler or the stream starts, without asking the authorizer,
  and counts the denial. Built for the handler's pipeline (`checksCaller: false`), it asks only the resource rules.
  What to do: pass the operation permission, or the requirement the handler is meant to have.
- **An actor's turns no longer run on the execution context of the code that reached it first** (`Elarion.Actors`,
  spec 0086 FR-042). An activation's loop started on the execution context of the first call, and kept it until the
  actor passivated: every later turn, whoever sent it, saw that caller's `Activity.Current`, culture, logging scopes and
  any value the application keeps in an `AsyncLocal`. Without a listener on the `Elarion.Actors` source, what the
  application traced inside a turn hung under the first caller's trace. Framework state leaked the same way: an actor
  first reached inside a call of a durable object was refused every later call to that object, and one first reached
  inside a schedule's job that runs in a tenant's store refused `ITenantLoop` in every later turn. The loop now starts
  on an empty execution context; its turns still run as the actor's module and as the application's code, and the
  `actor.process` span still parents under the caller's `actor.call` span. What to do: nothing, unless a turn relied
  on the first caller's context; pass what it needs as an argument of the call.
- **A TCP connection frames a queued send without another sender's execution context** (`Elarion.Connections`,
  spec 0086 FR-042). When sends contend, the frames queued behind the current writer are framed and written by a
  drainer task, which started on the execution context of the sender that handed it the queue. A custom
  `TcpMessageFramer` therefore framed every queued message with that sender's `Activity.Current`, logging scopes and
  `AsyncLocal` values. The drainer now starts on an empty execution context. What to do: nothing, unless a custom framer
  reads a value from the sender's flow: under contention it saw another sender's, and now it sees none there.
- **The outbox no longer sorts its whole backlog for every claim** (`Elarion.Messaging.Outbox`). The claim takes the
  oldest pending groups in the order of `occurred_on_utc, id`, but the only index for pending rows started with
  `target_role`, so PostgreSQL read every pending row and sorted them for each batch of 100: 0.1 ms with 100 rows
  pending, 2 ms with 10,000, 81 ms with 100,000 and 164 ms with 800,000, measured on PostgreSQL 18. With a small backlog
  nothing showed; after an outage of the consumers every claim paid for the whole backlog. Version 3 of the migration
  stream `Elarion.Outbox` adds `ix_elarion_outbox_messages_due` on `(occurred_on_utc, id)` for pending rows and drops
  `ix_elarion_outbox_messages_claim`, which nothing else used. A claim is now an index scan that stops after its batch,
  0.1 ms with 100,000 rows pending. The step runs with the next migration. It builds the index over the pending rows only, and publishing waits while it
  does: a moment with a normal backlog, longer when the step meets a large one.
- **A streamed file from a seekable stream answers ranges, and starts where the stream stands** (`Elarion.AspNetCore`).
  A `Range` request got the whole file. It now gets the part when the file states an `EntityTag` or `LastModified`. A
  stream handed over at a later position than its start announced the length of the whole stream, so the download broke
  off; it now announces what is left.
- **An Azure blob saved again while it is opened no longer mixes two versions** (`Elarion.Blobs.Azure`). The content was
  opened without checking that it belongs to the metadata read before. The store now reads both again, three times at
  most, and then fails with an `IOException`.
- **Leaving `QueryUnbufferedAsync` early no longer reads the rest of the result** (`Elarion.Sql`). A `break`, a `Take`
  or an exception disposed the reader, and Npgsql then read every row that was left before the call returned: 1.3 s
  after 10 of 3,000,000 rows. Outside a transaction the enumeration now cancels the command first, so the server stops
  and the connection is free within milliseconds. Inside the session's transaction or an ambient `TransactionScope` it
  still reads the rest, because PostgreSQL aborts the transaction a cancelled statement ran in. See
  [Insert many rows](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#insert-many-rows).
- **The schema keeps the type discriminator of a polymorphic case required** (`Elarion.Schema`, spec 0087). The export
  rebuilt each case's `required` list from the case's own members and so dropped the discriminator the serializer
  always writes and needs; a client could not tell the cases apart by it. A schema without a polymorphic record is
  unchanged.
- **The in-memory integration bus delivers on a host without EF Core** (`Elarion`, ADR-0223). Only
  the EF Core interceptors ever flushed its buffer. A unit of work that committed on the SQL session without an EF Core
  context, or on `UseInMemory()`, therefore dropped every event it published, with the warning "no transaction committed
  in this scope". The buffer now takes part in the session's transaction: a commit delivers, a rollback drops, and a
  rollback to a savepoint (a nested unit of work that rolls back) drops only the events published after the savepoint.
  A context enlisted in the session still delivers each event once. Without a database (`UseInMemory()`) an event is
  delivered at once. The package now references `Elarion.Sql`.
- **A cancellation right after a commit no longer loses the in-memory integration events of that commit**
  (`Elarion`, ADR-0223). The hand-over to the delivery pump took the caller's token, on the EF Core
  path as well. A client that disconnected the moment its transaction committed therefore made the commit throw
  `TaskCanceledException`, with the rows committed and the event never delivered. The hand-over after a commit now
  ignores the caller's token. A publish outside a transaction still honours it.
- **A consumer that publishes into a full delivery channel no longer stops in-memory delivery**
  (`Elarion`, ADR-0223). The pump is the channel's only reader and awaits each consumer, so a
  consumer that waited for room waited for itself. Every later event stalled until a restart, and stopping the host
  waited for its shutdown timeout. Such an event now goes to an overflow the pump drains, so nothing a consumer
  commits is lost.

  Any other publish or commit waits for room at most the new `EventBusOptions.DeliveryChannelWaitTimeout` (default
  5 seconds, `EventBus:DeliveryChannelWaitTimeout`), so a request no longer hangs behind a stuck consumer. It stops
  waiting at once when the host starts stopping, even while a consumer still runs. An event that cannot be taken is
  dropped with an Error log naming it.
- **A stored failure keeps a declared error** (`Elarion.Abstractions`, `Elarion`, ADR-0210, spec 0038). An idempotent
  command that stores its failures (`StoreFailures`) and failed with a declared error could not store it: the envelope
  is written with the framework's JSON metadata, which knows no module's types, so the write threw
  `NotSupportedException`. The error's data is now written with the metadata of its own type, and a replay reads it
  back as its case, for a caller in process as for a transport. A failure stored before the error's kind, message or
  shape changed is replayed as the error that was stored.
- **A module's settings need no JSON context of their own** (`Elarion.Generators`). The settings manager stores each
  value as JSON, but a module's generated JSON metadata held only its contract types, so saving a module's `bool?`
  setting failed at run time until the module declared a `JsonSerializerContext` listing it. The module's generated
  metadata (`{ModuleClass}ElarionJsonMetadata`) now also describes the value type of each `SettingDefinition<T>` its
  `[SettingDefinitions]` containers declare, and the types it reaches. A value type the generator does not describe
  is not an `ELRPC016` error: it still comes from a context, the module's or the host's, as before. A context a module
  declared only for its settings can be removed.
- **The host requirements name the types that protect columns** (`Elarion`). A module whose types inject
  `IColumnProtector` was listed as "handlers that use ProtectedColumns: …"; it now reads "types that protect columns:
  …", in the requirements list and the module template's README block.
- **A declared query that answers `int` from a `SELECT` answers the value selected** (`Elarion.Sql`, ADR-0196,
  ADR-0197, spec 0047). `int` was only the number of rows a declared query's statement changed; written over a
  `SELECT` to read one value, the method built and answered -1 on every call. It now answers the value the `SELECT`
  returns, as any single value.
- **An operation without a value starts on a host without the reflection fallback** (`Elarion.Abstractions`,
  `Elarion.AspNetCore`). A handler answering `Result<Unit>` (or the non-generic `Result`) builds without a diagnostic,
  but `MapElarion` threw `NotSupportedException` while mapping it, because mapping resolves the response type before
  it decides to answer `204` and no JSON context described `Unit`. The framework's own JSON context now does, so the
  operation answers `204` on the AOT-strict default as the [operation wire](https://elarion.wimmesberger.dev/docs/capabilities/transports/operations#answers-and-error-codes)
  page says.
- **`db status` and `db snapshot` note the snapshot's tables no EF Core context maps** (`Elarion.Sql`,
  ADR-0192, spec 0023, FR-026). The page said a table only one side knows is a note, but only a model's table the
  snapshot lacks was. One `note` after the contexts now names the snapshot's tables that no context maps, in the
  stream and schema of a table a context was compared with (the SQL tier's own tables, or one a context stopped
  mapping); views, other streams' tables and other schemas are left out. It does not fail `db status`. See
  [An EF Core model and the snapshot](https://elarion.wimmesberger.dev/docs/capabilities/migrations#an-ef-core-model-and-the-snapshot).
- **`db status` and `db snapshot` say when an EF Core model matches the snapshot** (`Elarion.Sql`, ADR-0192,
  spec 0023, FR-026). A context that agreed with the schema snapshot printed nothing, so the output did not show that
  it was compared at all. Each such context now prints one line, `AppDbContext matches the schema snapshot (9 table(s)
  compared).`, like the database's own line; it is not a `model` line and does not fail `db status`. See
  [db status](https://elarion.wimmesberger.dev/docs/reference/commands#db-status).
- **`migration add --from-dbcontext` refuses a create script that lacks tables the snapshot records** (`Elarion.Sql`,
  `Elarion.EntityFrameworkCore`, ADR-0188, spec 0023, FR-027). After some tables moved to the SQL tier, the
  context no longer mapped them, and `--kind B` silently wrote a baseline script without them: a new database built
  from it lacked tables the schema snapshot describes. When a snapshot records the stream, the command now compares the
  tables the script creates with the tables and views the snapshot records for that stream and, when the script lacks
  any, exits with 2 and names them; `--partial` writes it anyway with a `warning:` line naming them, for their
  statements to be added by hand. Without a snapshot it prints that the script was not checked; `--snapshot <file>`
  names another snapshot. `IModelScriptGenerator.GenerateCreateScript` now returns a `ModelCreateScript` (the script and
  the tables it creates; EF Core's leaves out a table excluded from migrations): an implementation of the seam returns
  one. See [migration add](https://elarion.wimmesberger.dev/docs/reference/commands#from-an-ef-core-context).
- **`migration add <name>` writes where the stream reads its scripts** (`Elarion.Sql`, spec 0023, FR-025).
  Without `--from-dbcontext` it still wrote the empty script to `Migrations/` of the host, where a stream that reads
  its scripts from another assembly never picked it up. It now finds the folder as `--from-dbcontext` does, takes
  `--stream <name>` for a module's stream (exit code 2 for one the plan does not have), exits with 2 and asks for
  `--output` when it cannot find the folder, prints the full path, and warns when the stream will not read the file. A
  host whose application stream reads its own `Migrations/` (`AddScripts(typeof(Program).Assembly, "MyApp.Migrations.")`)
  gets the same folder as before. See [migration add](https://elarion.wimmesberger.dev/docs/reference/commands#migration-add).
- **`migration add --from-dbcontext` writes where the stream reads its scripts** (`Elarion.Sql`, spec 0023,
  FR-025). It wrote the application's stream's script to `Migrations/` of the host, although the stream read its
  scripts from another assembly through `AddScripts`, which never picked the file up. Without `--output` it now writes
  into the folder the stream's `AddScripts` prefix names in the project of that assembly (found as the one project file
  of its name in the source tree), exits with 2 and asks for `--output` when it cannot find that project, prints the
  full path it wrote, and warns when the stream will not read the file (an `--output` no prefix covers, or no
  `AddScripts` at all). See
  [migration add](https://elarion.wimmesberger.dev/docs/reference/commands#from-an-ef-core-context).
- **`InsertManyAsync(rows, ct)` and the paging calls take the cancellation token directly** (`Elarion.Sql`).
  `InsertManyAsync(rows, string? sqlSuffix = null, CancellationToken = default)` did not compile with a token as its
  second argument (`CS1503`), and `QueryOffsetPageAsync(sql, request, sort, ct)` and
  `QueryKeysetPageAsync(sql, request, sort, ct)` failed the same way on their `maxSize`. Overloads now take the token
  after the rows, after the sort map, and after the requested sort of a keyset page; the calls that name it
  (`cancellationToken: ct`) are unchanged. See
  [Reads and writes](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#reads-and-writes).
- **A `required` member no longer makes a request's initialized members required** (`Elarion.Schema`): in a request
  with a `required` member, or a positional record, the schema listed every non-nullable member with an initializer
  (`int Take { get; init; } = 50`) in `required`, although the server accepts it missing, so the generated client made
  callers send it. The serializer builds such a type through a parameterized creator, and the export found no instance
  to read the initializers from; it now builds one through the type's constructor with each parameter's default. A
  `required` or `[JsonRequired]` member stays required even with an initializer, as the serializer refuses a call
  without it. Regenerate `rpc-schema.json` and the client. See
  [Requiredness](https://elarion.wimmesberger.dev/docs/capabilities/transports/schema-generation#requiredness).
- **A nullable member reached twice is optional in both places** (`Elarion.Schema`): System.Text.Json writes a member
  it reaches a second time (a type nested twice in one request or result, or a recursive type such as a `Parent`) as a
  `$ref` to its first schema, and the export read that reference as non-nullable and listed the member in `required`.
  The generated client then typed `tip: StepTip | null` in one place and `tip?: StepTip | null` in the other. The
  export now reads the nullability from the node the reference points to, so both places are typed alike. Regenerate
  `rpc-schema.json` and the client.
- **The in-memory unit of work warns once per host** (`Elarion`): a host on `UseInMemory()` logged its warning that
  commit and rollback do nothing for every command, since the unit of work is scoped and kept its "warned" flag per
  instance. The flag is now the host's.
- **A dictionary keyed by an enum that names its converter has generated JSON metadata** (`Elarion`): a contract that
  reached `Dictionary<Kind, int>` where `Kind` carries `[JsonConverter(typeof(JsonStringEnumConverter<Kind>))]` failed
  the build with `ELRPC016` ("has a key that is not a primitive or an enum"), as did one through
  `JsonStringEnumConverter` or `JsonNumberEnumConverter<Kind>`. Those converters read and write the key as a property
  name, so the generator now describes such a dictionary; an enum with any other converter stays refused as a key.
- **A nullable value object may map nullable columns** (`Elarion.Sql`): a property of a nullable `[SqlEmbedded]`
  value object that is not nullable itself no longer fails the build with `ELSQL024` against a nullable column of
  the snapshot, or with `ELSQL040` against a result column that allows NULL: the value object is stored as all of
  its columns NULL and read as null when they are.
- **A view column of a `NOT NULL` domain is not called non-null** (`Elarion.Sql.PostgreSql`): `db snapshot` recorded
  such a view column as non-null even when the view could return NULL for it, for example from the nullable side of a
  `LEFT JOIN`.
- **A host without `Elarion.JsonRpc` compiles** (`Elarion`): the bootstrapper writes the MCP tool table only when the
  host references `Elarion.JsonRpc`, whose types describe it. A host with no transport package, such as a worker or a
  module's test host, failed to compile with `CS0234` on `Elarion.JsonRpc`.
- **EF Core migrations on the SQL session are discovered** (`Elarion.EntityFrameworkCore`): the plan
  disposes the scope it discovers a context's migrations in asynchronously, so a context registered with
  `AddElarionDbContext`, which lives on the SQL session, no longer fails discovery.
- **The Web Push VAPID key pair lives in the tenant catalog** (`Elarion.WebPush`, ADR-0160): it is one pair for
  the application, so it has a catalog stream of its own, `Elarion.WebPush.Keys` (history
  `elarion_webpush_keys_schema_history`), and is read on the catalog session. Under a store per tenant the key store
  was refused for want of a tenant; on a host with one database nothing moves, and version 1 of the new stream finds
  the table the subscriptions' stream created before.
- **No grant warning when there is nothing to grant** (`Elarion`, ADR-0141): a host that granted no permission logged
  "No permission is granted" at start even when every operation was `[AllowAnonymous]`, or guarded only by a role, a
  claim, a policy or `[RequireAuthenticated]`. The start check now warns only when the permission catalog holds a
  permission, an operation's implicit one, a `[RequirePermission]` or a `[DeclarePermission]`.
- **The generated TypeScript client compiles under the stricter compiler flags** (`@swimmesberger/elarion-client-generator`):
  an application with `exactOptionalPropertyTypes` or `noUncheckedIndexedAccess` beside `strict` got errors in the
  generated `rpc-client.ts` (a `signal` that may be `undefined` handed to `fetch`, indexed reads typed `undefined` in
  the method tree, the file and upload paths, the decision helper and the media-type check), in the topic tree of
  `events-client.ts` and in the content-type check of an upload member's Zod schema in `rpc-schemas.ts`. The generated files now type-check with and without
  those flags; regenerate to pick it up.
- `db status` and `migration add --from-dbcontext` refuse a `--snapshot` that names a missing file (exit code 2). The default path may still be missing, which means no snapshot yet; a mistyped path skipped the check without a word.

### Security

- The EF Core and Identity packages move to 10.0.16, and `Elarion.AspNetCore.ProxyIdentity` references `Microsoft.Bcl.Cryptography` 10.0.16, the patched releases of [GHSA-47j5-f64q-w7xc](https://github.com/advisories/GHSA-47j5-f64q-w7xc) and [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). JwtBearer's IdentityModel still pulls the vulnerable `Microsoft.Bcl.Cryptography` 10.0.2, so the reference raises the floor for every application that uses the package; an application that uses JwtBearer directly needs the same reference.

### Documentation
- **One PostgreSQL.** A new page, [One PostgreSQL](https://elarion.wimmesberger.dev/docs/one-postgresql), says what an application
  can keep in the database it already runs, what that costs, how to size connections and find long transactions, what a dump does
  not hold, what a restored database does when a host starts on it, and when to move a part off.
- **A bundled generator runs wherever its package is in the restore graph.** The pages on installation, project and
  solution structure, hosting, the tutorial, troubleshooting and the package reference said NuGet analyzer assets are
  not transitive, so a generator would run only in an assembly that references its package directly. Measured on the
  packed packages (ADR-0210): the generators of `Elarion`, `Elarion.Sql` and `Elarion.Abstractions`, and the
  `buildTransitive` files, reach an assembly through another package and through a project reference alike. The pages
  now say so. The advice to reference a package directly where its attributes are used stays, for the reason that
  holds: the dependency is stated where it is used.
- **The Billing sample grants the packaged TimeTracking module's permission sets** (`samples/Billing`, ADR-0217, spec
  0064). TimeTracking declares "Book time" and "Plan tasks" on its module class; `Billing.Api/Program.cs` grants them to
  `employee` and `lead` next to `GrantAll("admin")`, and `Billing.Api/elarion-grants.json`, kept true by a test, lists
  what each role may do.
- **The Billing sample places the packaged TimeTracking module's navigation item** (`samples/Billing`, ADR-0215,
  ADR-0216, spec 0063). `Billing.Web/src/main.tsx` places `time-tracking.time`, which the module ranks 30, at 15, between
  Clients and Invoices. `Acme.TimeTracking.csproj` declares its UI package to pack (the static web assets SDK and an
  `ElarionUiPackage` item); Billing references the module as a project, so nothing is copied and
  `suite/time-tracking/web` stays a member of the npm workspace.
- **The Billing sample's modules keep their user interface in UI packages** (`samples/Billing`, ADR-0214, spec 0062).
  The Clients and Invoicing UI moved from `Billing.Web/src/modules` into
  `Billing.Application/Modules/{Clients,Invoicing}/web` (`@billing/clients`, `@billing/invoicing`), each with its own generated client, kit, labels and guarded route
  factory. Invoicing picks a client with Clients' `ClientField` and links one with `ClientLink`, and calls no Clients
  operation; Clients' book-time action gates on TimeTracking through `MergeVocabularies`. The web app generates the
  packages' clients before `tsc -b` and keeps a client of the host for the shell alone. The time-tracking package's
  schema moved to `suite/time-tracking/web/rpc-schema.json`, and its generated client is no longer committed.
- **The Billing sample and the tutorial send the invoice email after the commit** (`samples/Billing`,
  `docs/tutorial/background-work.mdx`, `docs/tutorial/frontend.mdx`). `CreateInvoice` enqueued the in-memory send job
  inside its transaction, so the job could run before the invoice committed, find nothing and drop the email. It now
  enqueues it on `IAfterCommit`. The response loses `sendJobId`, and `invoices.sendStatus` takes the invoice id and
  answers from the invoice row (`status`, `sentAt`, `invoices.not_found`), which survives a restart.
- **SQL mapping and Solution structure lead with the SQL tier** (`docs/capabilities/sql-mapping.mdx`,
  `docs/concepts/solution-structure.mdx`). SQL mapping no longer presents itself as the EF-free alternative: it is
  the main data-access path, with EF Core for applications already on it or on Identity's EF stores. Solution
  structure places SQL records in the shared kernel and the schema in migration scripts, and its graduation path
  is now a module that owns its schema and publishes read surfaces; the EF Core layout stays in callouts.
- **The Billing sample runs on the SQL tier** (`samples/Billing`). Its `Client` and `Invoice` are `[SqlRecord]`s, its
  handlers, jobs and consumers inject the SQL session, and the EF Core context, its configurations and the EF Core
  packages are gone. The duplicate email is a unique index answered as `ClientEmailTaken` through `[SqlUnique]`, the
  overdue job commits the status change and its events in a unit of work of its own, the schema scripts moved into
  `Billing.Application/Migrations`, and the build checks the records against the checked-in schema snapshot. The
  sample is again the compiled counterpart of the [tutorial](https://elarion.wimmesberger.dev/docs/tutorial).
- **The quickstart and the tutorial start on the SQL tier** (`Elarion.Sql`, `Elarion.Sql.PostgreSql`). The
  [Quickstart](https://elarion.wimmesberger.dev/docs/getting-started/quickstart) writes its table as a migration script,
  maps it with a `[SqlRecord]` and reads and writes it on the SQL session, against PostgreSQL, instead of an EF Core
  context on the in-memory provider. The [Tutorial](https://elarion.wimmesberger.dev/docs/tutorial) builds Billing the
  same way: one schema script, SQL records with key statements, the duplicate email answered by a unique constraint as
  the declared error `ClientEmailTaken`, the jobs as single statements, and the schema snapshot checked in the build.
  [Installation](https://elarion.wimmesberger.dev/docs/getting-started/installation) lists `Elarion.Sql` and the
  providers; [Project structure](https://elarion.wimmesberger.dev/docs/getting-started/project-structure)
  and [Why Elarion](https://elarion.wimmesberger.dev/docs/why-elarion) describe the SQL tier as the data access. EF Core
  stays the path for an existing EF model and for ASP.NET Core Identity; each page points to
  [Entity Framework Core](https://elarion.wimmesberger.dev/docs/capabilities/entity-framework) in one paragraph.
- The versions table on [Packages](https://elarion.wimmesberger.dev/docs/reference/packages#versions-an-application-pins) now has a row for every outside package Elarion's packages bring, directly or through another package, that an application may reference itself: among them the MCP SDK, `Microsoft.OpenApi`, OpenFeature, gRPC, the Azure SDK's core and MSAL, IdentityModel, Polly, Microsoft.FeatureManagement, the SQLite packages, Testcontainers, and JwtBearer, `Microsoft.AspNetCore.OpenApi`, `Microsoft.Extensions.Caching.Hybrid` and `Microsoft.Extensions.Resilience`, which ship outside the shared framework with a 10.x line that runs on .NET 11. The Microsoft.Extensions.AI row says that 10.11.0 also raises the OpenAI SDK, and with it `Azure.AI.OpenAI`'s, to 2.14.0. A test now also fails when a package Elarion brings is in neither the table, the shared framework, nor a reviewed list of packages left out.
- The versions table on [Packages](https://elarion.wimmesberger.dev/docs/reference/packages#versions-an-application-pins) adds `Microsoft.Extensions.AI.Abstractions` 10.11.0, which `Elarion.AspNetCore.Mcp` brings through the MCP SDK: an application that pinned an older Microsoft.Extensions.AI ran a mixed set of its packages without a warning. A test now fails when a row names less than Elarion's own packages resolve.
- [Packages](https://elarion.wimmesberger.dev/docs/reference/packages#versions-an-application-pins) lists the versions an application pins at least (EF Core and Identity 10.0.16, Npgsql 10.0.3, `Microsoft.Bcl.Cryptography` 10.0.16 beside JwtBearer): NuGet raises a lower pin to Elarion's without saying so. The hosting tutorial adds the `Microsoft.Bcl.Cryptography` reference beside JwtBearer.
- **Npgsql's command log is quiet in the samples** (Billing, EdgeTelemetry, TimeTracking): their `appsettings.json` sets
  `"Npgsql": "Warning"`, since Npgsql logs every command at `Information` under its own categories, which
  `"Microsoft.EntityFrameworkCore": "Warning"` does not reach. [Hosting › Logging](https://elarion.wimmesberger.dev/docs/capabilities/hosting#logging)
  says so for a host.
- **Elarion.Sql against EF Core** (`Elarion.Sql`). *SQL mapping* → *Performance* gains *Against EF Core*: each side's
  documented idiom on one schema, data set and connection pool, PostgreSQL 18, for reads (many rows, by key, a join, a
  keyset page), single writes (insert, optimistic update, insert-or-get, unique violation) and many rows (batch insert,
  set-based update and delete, a change per row), with time, throughput, allocations and ratios against EF Core.
  Elarion allocates about half or less of what EF Core does for every read and single write, and more only for the set-based
  update and delete by key; times are close where both send the same statement, and Elarion is ahead where it sends
  fewer. `InsertManyAsync` makes one
  round trip per row and is slower than EF Core's batched `SaveChangesAsync`; use `CopyInAsync` for more than a
  handful of rows. The benchmarks are in `tests/Elarion.Benchmarks` (`--filter "*SqlVersusEfCore*"`). See
  [Against EF Core](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#against-ef-core).
- **The Notebook sample: shared JSON metadata under NativeAOT** (`samples/Notebook`, ADR-0180). Two modules, Pages and
  Comments, reach the formatted text of a kernel assembly marked `[assembly: SharedJsonMetadata]`; neither module's
  generated metadata describes it, and both contribute the kernel's `ElarionSharedJsonMetadata`. The application
  publishes with NativeAOT without a trimming or AOT warning, and CI runs the native binary against the requests of the
  sample's tests (`samples/Notebook/aot-smoke.sh`). See
  [Shared-kernel types](https://elarion.wimmesberger.dev/docs/capabilities/serialization#shared-kernel-types).

## [0.5.2] - 2026-12-05

### Added
- **`Elarion.EntityFrameworkCore.Design`: migration Designer files carry no copy of the model** (ADR-0134, spec
  0009). A design-time package for the startup project, next to `Microsoft.EntityFrameworkCore.Design`. After
  `dotnet ef migrations add`, the new Designer file takes its model from the model snapshot (about 45 lines), and
  every older one loses its copy of the model's entities, each only after the SQL of its migration's `Up` and of the
  next migration's `Down` was generated with and without them and came out identical; a file that fails the
  comparison keeps them and the command says why. A migration's `Up`, `Down`, id and the snapshot never change.
  `dotnet ef migrations remove` refuses to rebuild the snapshot from a Designer file without entities, so the
  newest migration is removed by hand. `ElarionNewestMigrationDesignerFromSnapshot=false` keeps the newest Designer
  files whole instead (`ElarionWholeMigrationDesigners`, default 2), which keeps `migrations remove`;
  `ElarionSlimMigrationDesigners=false` turns the package off. See
  [Entity Framework Core](https://elarion.wimmesberger.dev/docs/capabilities/entity-framework#migration-designer-files).
- **`ELEFC003` and `ELEFC004`** (`Elarion.EntityFrameworkCore`, Info): a data operation without column types and a
  column operation without a store type make EF Core read the migration's model, which keeps that Designer file
  whole.
- **Kernel services: `[GenerateKernelServiceRegistration]`** (`Elarion.Abstractions`, ADR-0135). A `[Service]` class
  under no `[AppModule]` is a kernel service; declare one `static partial IServiceCollection
  AddKernelServices(this IServiceCollection services)` per assembly with the attribute, call it from the host, and the
  generator registers every kernel service of the assembly with its scope, contracts and hosted-service forwarder,
  never gated on a module. A service shared by two modules no longer needs a hand-written registration. See
  [Services](https://elarion.wimmesberger.dev/docs/concepts/services#kernel-services).

### Changed
- **`ELSG021` warns about a `[Service]` that nothing registers**: a class under no `[AppModule]` in an assembly
  that declares no `[GenerateKernelServiceRegistration]` method. Such a service was silently left out of DI before;
  with warnings as errors the build now fails until the method is declared (or the warning suppressed where the
  class is registered by hand). `ELSG022` and `ELSG023` reject a wrongly shaped or a second method.

## [0.5.1] - 2026-12-03

### Added
- **Leased work: bring a recurring row's next run forward with `BringForwardAsync`**
  (`Elarion.EntityFrameworkCore.LeasedWork`, ADR-0132). One `UPDATE` over the rows a request is about, in the
  caller's transaction: each row becomes due at the request's time, or `MinSpacing` after its last attempt began when
  that is later; a row already due sooner is left alone, and so is a row matching `BackingOff`. Returns how many rows
  became due sooner. See
  [Coordination](https://elarion.wimmesberger.dev/docs/capabilities/coordination#rows-that-recur-bringing-the-next-run-forward).
- **`exception.Outline()`** (`Elarion.Diagnostics`, ADR-0133) is what a log line says about a failure of an operation
  that handled personal data: the exception types from the outermost to the innermost, the code a provider attaches
  (`DbException.SqlState`, `SocketErrorCode`, the HTTP status) and, with `stackTrace: true`, the stack traces. It
  never reads a message. Log it as a value and pass no exception object:
  `logger.LogWarning("… failed: {Failure}", exception.Outline())`. See
  [Telemetry](https://elarion.wimmesberger.dev/docs/capabilities/telemetry#logging-a-failure-without-its-message).
- **Set placeholders: `QuerySets.Of<T>()` and `QuerySets.Unfiltered<T>()`** (`Elarion.Abstractions.Authorization`)
  name the queried store's set without holding the store, so a rule that goes `Via` an id column or a `(kind, id)`
  pointer, or reads a link table inside `Rows`/`ForUser`, is a static value instead of a function of the `DbContext`.
  Entity Framework Core resolves them when the context options call **`UseElarionQuerySets()`**
  (`Elarion.EntityFrameworkCore`); an unresolved placeholder fails and names itself. `QueryAuthorizers.Via` also takes
  a single reference (`Via<TaskItem, Contact>(task => task.Contact, rule)`). See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#visible-through-an-owner-as-part-of-a-rule).
- **Decimal bounds and decimal places: `[DecimalRange]` and `[MaxDecimalPlaces]`** (`Elarion.Abstractions.Validation`).
  `[DecimalRange(typeof(T), nameof(T.Min), nameof(T.Max))]` is a `RangeAttribute` whose bounds are read from two static
  `decimal` members, so a bound is declared once and exactly (no `double` twin); `[MaxDecimalPlaces(n)]` refuses a value
  with more than `n` decimal places. Both let `null` pass and carry their `ErrorMessage`; the validation decorator
  enforces them, and the schema (with MCP), the OpenAPI document and the generated Zod client carry them as
  `minimum`/`maximum` and `multipleOf` (`.multipleOf(0.1)`); `rpcLimits` lists `multipleOf`. See
  [Validation](https://elarion.wimmesberger.dev/docs/concepts/validation#decimal-bounds-and-decimal-places).
- **`[PresenceRequired]`** on a request type or member refuses a call that leaves out a nullable member System.Text.Json
  requires (a constructor parameter without a default, a `required` or `[JsonRequired]` member) with invalid params,
  instead of binding `null` — so a caller that predates a new member of an update command no longer clears the stored
  value. An explicit `null` still clears; members with a default stay optional. The schema lists such members as
  required, admitting `null`. Opt-in: unmarked requests keep the ADR-0082 rule. See
  [Schema generation](https://elarion.wimmesberger.dev/docs/capabilities/transports/schema-generation#nullable-members-that-must-be-sent).
- **`ELRPC016`** reports a `[Handler]` whose request or response type no `JsonSerializerContext` of its assembly
  lists or reaches, so a forgotten `[JsonSerializable]` shows at the handler instead of as a failed call or schema
  export. A suggestion by default (an HTTP-only host rightly lists neither); raise it with
  `dotnet_diagnostic.ELRPC016.severity = warning`. Silent in an assembly without a context and for types of other
  assemblies. See
  [Serialization](https://elarion.wimmesberger.dev/docs/capabilities/serialization#per-module-json-contexts).
- **One transaction per item: `DbContext.RunEachInTransactionAsync`** (`Elarion.EntityFrameworkCore.UnitOfWork`). A
  job that walks a list of rows runs each in its own transaction: the work's `true` saves and commits, `false` rolls
  back as skipped, an exception rolls back, is logged and counted, and the run goes on. The change tracker is cleared
  after every item; the result carries the committed, skipped and failed counts. See
  [Persistence and transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#one-transaction-per-item).
- **Permanent idempotency keys: `[Idempotent(RetentionHours = IdempotentAttribute.Permanent)]`.** The store writes no
  expiry and the retention purge skips the key, so a retry replays the first answer however late it arrives.
  `IIdempotencyStore.CompleteAsync` treats `Timeout.InfiniteTimeSpan` as "never expires"; a custom store must do the
  same. See [Idempotency](https://elarion.wimmesberger.dev/docs/concepts/idempotency#how-long-a-key-lasts).
- **`[Service(AsSelf = true)]`** also registers the class itself as the one registration that creates the instance;
  its interfaces forward to it. The new warning `ELSG020` reports a constructor of a `[Service]` or handler class that
  injects a `[Service]` class registered only under its interfaces, which fails when the container resolves it. See
  [Services](https://elarion.wimmesberger.dev/docs/concepts/services#injecting-the-class-itself).
- **Shared idempotent operations: `[Idempotent(Operation = "…")]`** (ADR-0126). Handlers that name one operation share
  one key space, so a key used through one command replays its stored answer through the other (finalising directly or
  by approving). `IIdempotencyPayloadPolicy` gains `Operation` (a default member). `ELIDEM005` rejects a blank name and
  `ELIDEM006` handlers of one operation with a different success type, `Scope` or `Fingerprint`. See
  [Idempotency](https://elarion.wimmesberger.dev/docs/concepts/idempotency#one-operation-two-commands).
- **Commands invalidate the queries that read what they write: `[Reads]`/`[Writes]`** (ADR-0124). Every operation
  has resources, by default its name's prefix up to the last dot; `[Reads("…")]` on a query and `[Writes("…")]` on a
  command add to them (`IncludeNameResource = false` replaces the default). The schema exports declared resources per
  method (`resources`), and the generated `rpc-client.ts` exports `RpcResource` (the union), `rpcMethodResources`,
  `queriesInvalidatedBy(method)` and `invalidationKeys(method, { invalidate?, also? })`, which a mutation hook passes to
  `queryClient.invalidateQueries`. Warnings `ELRPC014` (a written resource no query reads) and `ELRPC015` (`[Reads]` on
  a command or `[Writes]` on a query). See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#invalidating-queries-after-a-command).
- **After-commit work: `IAfterCommit`** (ADR-0123). A handler, or a scoped service it calls, enqueues work with
  `afterCommit.Enqueue(async stopping => …)`; an auto-attached `AfterCommitDecorator`, outside every unit-of-work owner,
  runs it once the outermost handler of the scope returned a successful `Result` — after the commit for a command, after
  the handler for a query or a `[NoTransaction]` command. Nothing runs on a failure, a rolled-back preview or an
  idempotent replay; a failing nested handler discards only its own work. The work gets the host's stopping token,
  and an exception in it is logged without changing the answer. Best-effort and in-process: durable follow-ups still
  belong in the outbox or leased work. The generated `AddElarion` registers it (`AddElarionAfterCommit()` otherwise).
  See [Persistence & transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#work-after-the-commit).
- **`[TransactionIsolation(IsolationLevel.Serializable)]`** (ADR-0123) opens a command's framework transaction at the
  declared level; `UnitOfWorkOptions` gains `IsolationLevel`, honored by the EF Core and SQL-tier units of work. A
  nested unit of work that asks for a level other than the ambient transaction's throws.
- **Member-scoped permissions: `[RequirePermissionFor]`** (ADR-0121, spec 0008). A handler that serves several kinds of
  record requires the permission of the kind its request names: `[RequirePermissionFor(nameof(Query.Kind), Verbs.Read,
  AnyOf = [ElarionPermissions.Settings.Read])]`, with `[PermissionResource("properties")]` on each member of the enum.
  The authorization decorator (unary and stream) resolves the permission per call through a generated, reflection-free
  binding and `IPermissionChecker`; a null member or an undeclared value is satisfied only by `AnyOf`. Build errors
  `ELAUTH007`–`ELAUTH010` cover a member that does not resolve, a member that is not an enum, an enum value without a
  resource and an argument the generator cannot read. The schema exports it as `requires.memberPermissions` (wire
  names), the generated `rpcMethodInfo` carries it, and `canCall` from `@swimmesberger/elarion-contributions` decides it
  from the call's params (`canCall(info, caps, { params })`), conservatively without them. See
  [Authorization](https://elarion.wimmesberger.dev/docs/concepts/authorization#permissions-that-depend-on-a-request-member).
- **`rpcLimitsOf(method, path)` and pattern limits in the generated client.** `rpc-schemas.ts` reads one params member's
  declared limits by dotted path, typed for the declared paths and open to any string (`{}` where none are declared),
  so a form field stops copying `maxLength`. `rpcLimits` now also carries a member's anchored `pattern` and
  `notBlank: true` for a string the server refuses when blank. See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#limits-presets-sort-keys-and-constants).

### Changed
- **A refused request body names its members.** JSON-RPC answered a body the serializer could not read with
  "Invalid params: could not deserialize". It now answers the refused members and why, in the shape of a failed
  validation (`fieldErrors` keyed by member path) under the same `-32602` and `invalid_params`; the messages are the
  constants of `RequestBodyRefusal`. MCP answers the same text and data instead of the serializer's message, which
  named CLR types. A client that matched the old message text must change. See
  [Result and errors](https://elarion.wimmesberger.dev/docs/reference/result-and-errors#a-refused-request-body).
- **An enum member holds a declared value, or the read fails.** `"kind": 99`, `"99"` and a comma list on an enum
  without `[Flags]` used to reach the handler as an undefined value; the canonical options now refuse them, for
  members typed as an enum, a nullable enum, or an array, list or dictionary of them, and name the member. A declared
  value is accepted however it is written. Handlers need no `Enum.IsDefined` check for request members. This also
  applies to stored JSON read through the canonical options. See
  [Serialization](https://elarion.wimmesberger.dev/docs/capabilities/serialization#enum-members-hold-declared-values).
- **TypeScript client:** a params member that is both required and nullable in the schema is typed `T | null` (was
  `T | null | undefined`) and validated with `.nullable()` (was `.nullish()`), so it must be sent. Elarion exports that
  shape only for `[PresenceRequired]` members; result types are unchanged. Every generated `RpcMemberLimits` gains
  `multipleOf?: number`.
- Every scoped handler's generated pipeline gains `AfterCommitDecorator` (conditional, just inside observability) once
  `IAfterCommit` is registered, which the generated `AddElarion` now does. `TransactionDecorator` gains an optional
  `HandlerMetadata` constructor parameter, which the generator supplies.
- `AuthorizationRequirements` gains `MemberPermissions` (an `init` property). A custom `IAuthorizer` must evaluate it as
  it evaluates `Resources`; `ClaimsAuthorizer`, and every authorizer that wraps it, does. `AuthorizeGateAsync` ignores
  it, because it reads the payload.
- **Breaking for exhaustive switches:** `canCall`'s `CallDecision` gains `{ allowed: false, reason: 'params', member }`;
  an exhaustive `switch` over `reason` must handle it.
- `ELIDEM003` also rejects a `RetentionHours` above 1 000 000, which overflowed the expiry at run time; use
  `IdempotentAttribute.Permanent` for a key that never expires.
- **Breaking:** `IUnitOfWorkFailureTranslator.Translate` takes a `UnitOfWorkFailureContext` instead of the bare
  exception (ADR-0127). The context carries `Exception` and `Handler`, the `HandlerMetadata` of the handler whose unit of
  work failed, so a translator can answer for one module's handlers only and return `null` for the rest. Change
  `Translate(Exception exception)` to `Translate(UnitOfWorkFailureContext context)` and read `context.Exception`. See
  [Persistence and transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#constraint-violations-as-results).
- `rpc-schemas.ts` imports the `RpcMethods` type whenever it emits `rpcLimits`, and `rpcLimits` gains entries for
  members with a `pattern` or a `[Required]` string.

## [0.5.0] - 2026-11-27

### Added
- **`Elarion.Calendars`: iCalendar files** (ADR-0109). `CalendarReader` (`AddElarionCalendars`) reads uploaded `.ics`
  files leniently into events and to-dos, each with its typed value, its lossless component and every problem located
  under a stable `calendar.*` code, with `AddError` for the application's own and `ToAppError`; files from Google,
  Outlook, Apple and municipal feeds read without repairs (byte-order marks, UTF-16, unfolded lines, Windows and vendor
  `TZID`s, truncated times, Exchange all-day flags), and a line that is not UTF-8 is decoded with a fallback encoding.
  `TZID`s resolve through the system (legacy ids such as `US/Eastern` included) and then the file's `VTIMEZONE`;
  typed items copy deeply with `Clone()`; `CalendarRecurrence` expands rules, extra and
  excluded dates and overrides within a window, bounded by caps; `CalendarWriter` writes calendars and feeds to a
  stream, an `ElarionFile` or a streamed file, byte-identical for the same input, with a `VTIMEZONE` per zone used. No
  reflection and no third-party library, so applications keep publishing with NativeAOT. See
  [Calendars](https://elarion.wimmesberger.dev/docs/capabilities/calendars).
- **`Elarion.Contacts`: vCard contacts** (ADR-0110). `ContactReader` (`AddElarionContacts`) reads uploaded `.vcf` files
  of vCard 2.1, 3.0 and 4.0, and files that mix them, as Android, Apple, Google, Outlook, Thunderbird and Nextcloud
  write them, into a fixed `Contact` model over a lossless property list: every vCard is an entry with its contact and
  every problem a located error under a stable `contact.*` code, with `AddError` for the application's own and
  `ToAppError`. Text is decoded by a byte-order mark, else per value by `CHARSET`, UTF-8 or `FallbackEncoding`, without
  registering an encoding provider; photos are decoded inline and never fetched; size, contact, property, line and photo
  limits bound hostile uploads. `ContactWriter` writes vCard 3.0 or 4.0 deterministically, forward-only to a stream, an
  `ElarionFile` or a streamed file. No reflection and no third-party library, so the application still publishes with
  NativeAOT. See [Contacts](https://elarion.wimmesberger.dev/docs/capabilities/contacts).
- **WebDAV core and store: `Elarion.WebDav`, `Elarion.WebDav.EntityFrameworkCore`** (ADR-0111, spec 0006). The
  foundation of CalDAV: `DavDispatcher` answers `OPTIONS`, `PROPFIND` (depth 0 and 1; `infinity` is `403
  propfind-finite-depth`), `REPORT sync-collection` (RFC 6578, with `507` truncation and `403 valid-sync-token` for an
  expired or foreign token) and `GET` over the current user's principal, homes, published collections and their
  objects, read-only (`403 need-privileges` for every write method), from request records without ASP.NET Core. Bodies
  are read with DTDs refused and `MaxBodyBytes`, `MaxXmlDepth`, `MaxXmlElements` (`WebDavOptions`).
  `[GenerateElarionDavStore]` maps the `elarion_dav_collections`, `elarion_dav_objects` and `elarion_dav_changes` tables
  onto the application's `DbContext` (`ELDAV001` without `[GenerateDbSets]`); the EF store joins the context's
  transaction, writes nothing for unchanged bytes, serialises writers per collection under its row lock and prunes its
  journal while the collection changes (`JournalRetention`, `MaxJournalRowsPerCollection`). See
  [CalDAV](https://elarion.wimmesberger.dev/docs/capabilities/caldav).
- **CalDAV server: `Elarion.CalDav`** (ADR-0111, spec 0006). A module declares a calendar source, a query request
  implementing `ICalDavSource<TSelf>` registered with `AddElarionCalDavSource<TQuery>()`, whose ordinary handler returns
  the calendars (`PublishedCalendarInfo`: key, name, color, description, component kinds, time zone) the current user
  may see; every DAV request runs the sources through the handler pipeline as that user, and a source without a
  registered handler stops the host from starting. `ICalDavPublisher` publishes,
  removes and replaces `Elarion.Calendars` objects in the handler's transaction (no change for equal bytes; `METHOD`, a
  missing `DTSTAMP` or an unregistered source throw). Calendars answer the properties iOS, macOS, Thunderbird, DAVx5 and
  Evolution read, read-only, and the reports `calendar-multiget`, `calendar-query` (every RFC 4791 filter, the §9.9
  time-range table over recurrences, floating times in the calendar's zone), `free-busy-query`, `expand`,
  `limit-recurrence-set` and partial `calendar-data`. `CalDavOptions` embeds `CalendarReadOptions` and
  `CalendarExpandOptions`. See [CalDAV](https://elarion.wimmesberger.dev/docs/capabilities/caldav).
- **CalDAV client** (ADR-0111, spec 0006). `CalDavClient` over an application's `HttpClient` discovers an account from a
  URL (`current-user-principal`, `/.well-known/caldav`, `calendar-home-set`), lists its calendars (name, color,
  component kinds, writable, `sync-collection`), and syncs a calendar one step at a time: `SyncAsync(calendar, state)`
  returns the changed objects read by `CalendarReader`, the removed names and a new state string, using
  `sync-collection` and falling back to an ETag comparison. `PutAsync` and `DeleteAsync` send `If-Match` (or
  `If-None-Match: *`). Credentials come from an `Authorization` delegate (Basic app passwords, OAuth bearer tokens).
  Refusals, missing calendars, oversized or invalid answers are `CalDavResult` errors with `CalDavErrorCodes`
  (`caldav.*`), never exceptions; limits are `CalDavClientOptions` (`MaxResponseBytes`, `MaxXmlDepth`,
  `MaxObjectsPerStep`, …). The state serializes through a source-generated JSON context, so NativeAOT stays clean.
- **CalDAV feeds** (ADR-0111, spec 0006). Every published calendar is also one `.ics` document at
  `{prefix}/feeds/{token}.ics` for Outlook and Google Calendar, where the token is an app password created with
  `AppPasswordScope.CalendarFeed(address)`; `CalDavLinks.FeedUrl` builds the URL. The feed answers `404` when the token
  is unknown, revoked or of another scope, or its user no longer sees the calendar through its source; it holds each
  `VTIMEZONE` once, streams from the store, and answers `304` to a current `If-None-Match`. `CalDav:FeedsEnabled`
  turns it off.
- **CalDAV host: `Elarion.WebDav.AspNetCore`** (ADR-0111, spec 0006). `app.MapElarionDav()` maps the DAV route group
  under `WebDav:Prefix` with the WebDAV methods, requiring only the schemes of `WebDavHostOptions.AuthenticationSchemes`
  (the app-password scheme by default, so a browser session never drives DAV and an app password reaches no other
  endpoint), seeds the dispatch scope with the DAV principal after authentication, and redirects
  `/.well-known/caldav` with `301` to the prefix. iOS, macOS, Thunderbird, DAVx5 and Evolution add an account from the
  host name, an e-mail and an app password.
- **CardDAV server: `Elarion.CardDav`** (ADR-0113, spec 0007). Contacts appear as read-only address books in iOS,
  macOS, Thunderbird, DAVx5 and Evolution, beside the calendars, from the same store, host and app passwords. A module
  declares an address-book source, a query request implementing `ICardDavSource<TSelf>` registered with
  `AddElarionCardDavSource<TQuery>()`, whose ordinary handler returns the address books (`PublishedAddressBookInfo`:
  key, name, description) the current user may see; a source without a registered handler stops the host from
  starting. `ICardDavPublisher` publishes, removes and replaces `Elarion.Contacts` contacts in the handler's transaction
  as vCard 3.0 (no change for equal bytes; a missing UID or name, or a duplicate UID in a replace, throw). Address books
  answer `addressbook-home-set`, `supported-address-data` (3.0 and 4.0) and the core properties, and the reports
  `addressbook-multiget` and `addressbook-query` (`prop-filter`, `param-filter`, `text-match` with every match type and
  collation, `limit`); `address-data` and `Accept` convert a card to vCard 4.0 with the stored ETag. `MapElarionDav()`
  adds `/.well-known/carddav`, and `OPTIONS` names `addressbook`. `CardDavOptions` embeds `ContactReadOptions`. See
  [CardDAV](https://elarion.wimmesberger.dev/docs/capabilities/carddav).
- **Contact groups** (ADR-0114). `ContactKind.Group` and `Contact.Members` (built with `ContactMember.FromUid`) read
  from `KIND:group`/`MEMBER` and Apple's `X-ADDRESSBOOKSERVER-KIND`/`X-ADDRESSBOOKSERVER-MEMBER`, and are written in Apple's
  form in vCard 3.0 and as `KIND:group` with `MEMBER` in 4.0. `Elarion.CardDav` publishes groups, converts them between
  the versions, and matches `KIND` and `MEMBER` filters against either form; publishing a contact with more properties
  than `CardDav:ContactRead:MaxPropertiesPerContact` throws.
- **Live address books** (ADR-0113 amendment, spec 0007 FR-035–FR-041). `AddElarionCardDavLiveSource<TQuery,
  TAddressBooks>()` registers an address-book source whose contacts are read per request, as the current user, from a
  scoped `ICardDavLiveAddressBooks` (`ListAsync` → names and ETags, `GetAsync(names, DavContentPurpose)` → `Contact`s,
  `GetCTagAsync`, by default a hash of the listing), for address books whose contacts are filtered per viewer by rules
  that change without the contacts changing. They are answered by `getctag` only: no `sync-token`, no `sync-collection`
  (`403 supported-report`), no `getcontentlength` in a listing; a query asks for `DavContentPurpose.Query`, so photos can
  stay out. The WebDAV core carries it as `DavCollection.Live` (`IDavLiveCollection`) and
  `DavContext.ListMembersAsync`/`GetMembersAsync`. See
  [CardDAV](https://elarion.wimmesberger.dev/docs/capabilities/carddav#live-address-books-contacts-filtered-per-viewer).
- **Explicit collection URL segments.** `PublishedAddressBookInfo.Segment` and `PublishedCalendarInfo.Segment` (and
  `DavCollection.Segment`) serve a collection at a segment of the application's choice instead of `{source}.{key}`, so a
  replaced DAV server keeps the URLs devices stored; validated, matched exactly, unique per home, and without effect on
  the store address or the sync token. `CardDavAddress.MemberNameOf(uid)` gives a published contact's member name.
- **`WebDav:RefuseWhenNoCollections`** answers `403` on the whole DAV surface (but `OPTIONS`) to a user who sees no
  collection of any protocol. Default off.
- **`AddElarionIdentityAppPasswordPrincipals<TUser>(canSignIn)`** also refuses a user a registered
  `SignInManager<TUser>.CanSignInAsync` refuses (confirmed account, `IUserConfirmation<TUser>`), and takes an optional
  rule of the application's own (deactivated, past an end date), so it need not replace the principal factory.
- **`app_password.limit_reached` carries `AppPasswordLimitReachedData { MaxPerUser }`** as its data, so the message can
  be worded in the user's language without reading the options. See
  [App passwords](https://elarion.wimmesberger.dev/docs/capabilities/app-passwords#creating-listing-and-revoking).
- **DAV conformance with other projects' suites.** About 420 cases from Apple's CalDAVTester, litmus, sabre/dav,
  Radicale, Xandikos, Cyrus, python-caldav, dav4jvm and vdirsyncer now run as Elarion's tests, and the faults they found
  are fixed. `CalDavClient` reads a propstat without status as 200, removes what a multiget leaves out, lets the last
  entry of an href win, stops paging when a truncated answer's token does not move, refuses an https-to-http redirect,
  fetches members by the server's href, discovers accounts without `current-user-principal` or `calendar-home-set` and
  with several homes (`CalDavAccount.HomeUrls`), and reads bare ETags, 409 conflicts and failed 207s to writes. The host
  passes the request path through undecoded; responses drop characters XML forbids; an invalid `sync-level` or
  `propfind` body answers 400; `calendar-query` and `addressbook-query` work on an object's URL; recurring journals,
  absolute alarm triggers, `novalue`, the request's `C:timezone` in `expand` and the `supported-collation` precondition
  work; `expand` without a valid range answers 400. Recurrence keeps DTSTART before an earlier UNTIL and takes BYWEEKNO's
  day from DTSTART. `DavContext.Items` holds per-request values for protocols.
- **`Elarion.WebDav`: a protocol may answer another representation on `GET`.** `IDavProtocol.GetRepresentationAsync`
  (a default member answering the stored bytes) returns a `DavRepresentation`; CardDAV uses it for vCard 4.0.
- **`Elarion.AspNetCore`: endpoints can opt out of cross-origin protection.**
  `.DisableElarionCrossOriginProtection(pathPrefix)` adds `CrossOriginProtectionExemptMetadata`, which
  `UseElarionCrossOriginProtection` honours for the selected endpoint and, through the metadata's path prefix, before
  routing; the DAV routes use it.
- **App passwords: `Elarion.AppPasswords`, `Elarion.AppPasswords.EntityFrameworkCore`, `Elarion.AppPasswords.AspNetCore`**
  (ADR-0111, spec 0006). Calendar apps and calendar subscriptions authenticate without a browser sign-in.
  `IAppPasswords` creates a named app password for a user with a scope (`AppPasswordScope.Dav`, or
  `AppPasswordScope.CalendarFeed(source, key)` for a feed token) and returns its secret once, lists without secrets,
  revokes by deleting, and verifies with a last-use write at most once per `LastUseInterval`. A secret is a
  configurable prefix (`elap_`) and 256 random bits; only its SHA-256 (standard Base64) is stored. A user past
  `MaxPerUser` (10) gets `app_password.limit_reached`, a foreign or unknown id `app_password.not_found`
  (`AppPasswordErrorCodes`). `[GenerateElarionAppPasswords]` maps the `elarion_app_passwords` table onto the
  application's `DbContext` (`ELAPW001` without `[GenerateDbSets]`).
  `AddAuthentication().AddElarionAppPasswordAuthentication()` adds a hand-written, NativeAOT-safe scheme for HTTP Basic
  and for feed tokens in `{/dav}/feeds/{token}.ics`, with the events `OnVerifyCredential`, `OnValidateUserName`,
  `OnCreatePrincipal` and `OnAuthenticated`, the claims `elarion:app_password_id` and `elarion:app_password_scope`, a
  `401` Basic challenge and a `403` without one; `AddElarionIdentityAppPasswordPrincipals<TUser>()` creates the
  principal through ASP.NET Core Identity. Applications with app passwords of their own keep their store behind the
  events, or copy their rows when they hashed the same way. See
  [App passwords](https://elarion.wimmesberger.dev/docs/capabilities/app-passwords).
- **`Elarion.Spreadsheets`: spreadsheet records** (ADR-0108). A `partial` class marked `[SpreadsheetRecord]` maps to
  the rows of a worksheet through a bundled generator, with no reflection, so the application still publishes with
  NativeAOT. `SpreadsheetWorkbook` writes records as an `.xlsx` workbook, forward-only to a stream, an `ElarionFile` or
  a streamed file, with a styled frozen header, number and date formats, measured widths and dropdown lists for choice
  columns; writing no records gives a fill-in template. `SpreadsheetReader` (`AddElarionSpreadsheets`) reads `.xlsx`,
  `.xlsb` and `.xls` into a result with every row, every problem located at its cell under a stable `spreadsheet.*`
  code, the columns the file states, and `ToAppError`; each row is validated with the record's DataAnnotations. A
  foreign layout reads as plain rows of typed cells. `[SpreadsheetChoice(Aliases = …)]` on an enum member adds spellings
  that read as the member but are never written or offered. Mapping problems are build errors
  `ELSHEET001`–`ELSHEET008`. See
  [Spreadsheets](https://elarion.wimmesberger.dev/docs/capabilities/spreadsheets).
- **`Elarion.Spreadsheets`: worksheets shaped per call** (ADR-0108, amendment 2026-11-27). A worksheet whose columns
  are known only at run time is a `SpreadsheetSheetDefinition` of `SpreadsheetColumnDefinition`s (`Text`, `Number`,
  `Boolean`, `Date`, `DateTime`, `Time`, `Choice`), written by `SpreadsheetWorkbook.AddWorksheetAsync(sheet, rows)` from
  rows of values with the same header, formats, widths and dropdowns as a record; each value is a cell of its own type,
  so a total row's label can stand in a date column. `SpreadsheetWorksheetOptions` gains `IncludedColumns` and
  `ExcludedColumns` (by property name, for columns that depend on a permission) and `FooterRows`;
  `SpreadsheetWorkbook.ToFileAsync(fileName, write)` fills an `ElarionFile` with several worksheets.
  `[SpreadsheetColumn(Choices = nameof(Labels))]` gives a `string` column a dropdown from a static
  `IReadOnlyList<string>` of the record (`ELSHEET009` otherwise), and `StrictChoices` reads only those labels.
  `SpreadsheetReader.ReadRows(ReadOnlyMemory<byte>)` and `Open(ReadOnlyMemory<byte>)` read a workbook already in
  memory synchronously, and `SpreadsheetCell.NumberFormat` carries a number or date cell's format code. The docs now say
  that a plain-rows read counts the header row against `MaxRows`, and that `too_many_rows` and `too_many_columns` keep
  the rows read before them.
- **`Elarion.Spreadsheets`: general columns, title rows, hidden worksheets, synchronous writes** (ADR-0108, amendment
  2026-11-27, second round). `SpreadsheetColumnDefinition.General(header)` (`SpreadsheetValueKind.General`) declares a
  column of text, numbers or both without a format of its own. A run-time worksheet takes `SpreadsheetWorksheetOptions`
  (`AddWorksheetAsync(sheet, rows, options, ct)`), so its total row is a footer row without dropdowns; a column filter
  there is refused. `ToFileAsync(records, fileName, worksheetOptions, …)` gives the one-line file worksheet options.
  `SpreadsheetWorksheetOptions` gains `TitleRows`, written above the header row, which moves down and stays frozen, and
  `Hidden`; the workbook opens on its first visible worksheet. `SpreadsheetWorkbook.ToBytes(records)` and
  `ToBytes(sheet, rows)` write a workbook into memory synchronously, without blocking on a task. A call that passes a
  literal `null` as the third argument of `ToFileAsync(records, fileName, …)` is now ambiguous; name the parameter.
- **`[ValidationRoot]`: validate a type outside a handler request** (ADR-0108). A marked type gets the same generated,
  constant-constructed validation metadata as a handler request, in the module whose namespace contains it, and is
  validated through `IRequestValidator.ValidateAsync`. A marked type with validation attributes outside every module is
  the build error `ELVAL004`; `ELVAL002` now also covers such a type in a compilation without `Elarion.Validation`. See
  [Validation](https://elarion.wimmesberger.dev/docs/concepts/validation#validating-outside-a-handler-request).
- **`ElarionStreamedFile.Length`: a streamed file states its size.** A forward-only stream whose size is known (a
  decoded message part) or a writer that produces a known count sets `with { Length = … }`; the response sends it as
  `Content-Length`, so a browser shows the download's progress, and counts the bytes written: a content that writes
  more or fewer aborts the connection like any other failure after the first byte. See
  [HTTP endpoints](https://elarion.wimmesberger.dev/docs/capabilities/transports/http-endpoints#streamed-files-http-only-endpoints).
- **Proxy identity: `AwaitRefreshOnUnknownKey`.** For an issuer that rotates by replacing its signing key, a token
  naming a key the current keys do not hold can wait for one fetch of the key endpoint instead of being refused until
  the background refresh lands. The fetch is single-flight, at most one per `RefreshInterval`, awaited at most
  `UnknownKeyRefreshTimeout` (five seconds), and the keys it found validate for `RefreshInterval`. Off by default. See
  [Proxy identity](https://elarion.wimmesberger.dev/docs/capabilities/proxy-identity#signing-keys).
- **Generated TypeScript client: timeouts, error mapping and retries.** `RpcClientOptions.timeoutMs`, `timeoutFor(method)`
  and a per-call `timeoutMs` abort a request with `RpcTimeoutError`, and a handler's `[ClientTag("timeout", "180s")]` is
  read as its method's default; `mapError(error, context)` turns every error a call or batch throws into the
  application's own; `isRetryable(error)` tells what a retry can clear (network, timeout, `408`/`429`/`5xx`,
  `internal`, `idempotency.in_progress`) from a decided answer; `isServiceUnavailable(error)` recognises a `503`. All
  look through `cause`. See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#timeouts-error-mapping-and-retries).
- **Generated TypeScript client: `--import-extension ts`.** The generated files can import each other by their `.ts`
  names, so plain Node (type stripping, `node --test`) loads them without a bundler. The default stays `.js`.
- **TanStack Start adapter: the status of a failed SSR render.** `ssrStatusFor(error)` maps the server's unauthorized,
  forbidden and not-found answers to `401`, `403` and `404` and an unavailable service (a `503` from the server or the
  platform in front of it) to `503`, after the application's own `classify(error)` option, which sees the error and
  each `cause` first and maps the application's own error types. `withResponseStatus(result, status, headers?)`
  rewrites what Start's handler callback returns, a `Response` or the `{ response, serverSsrCleanup, dispose }` stream
  result, in the shape it came. The stream's cleanup stays attached, and the given headers (a `Retry-After`) are set
  over the rendered ones. See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#the-status-of-a-failed-ssr-render).

- **`ELMOD008`: a module that injects another module's contract declares the dependency.** A `[ModuleContract]`'s
  implementation is registered with the module that owns it, so it is gone when that feature module is disabled. The
  analyzer now warns when a type injects a contract of another feature module that its module's `DependsOn` does
  not name (a Core module's contract needs none). Module contracts also document that a contract returning
  `IQueryable<T>` runs on the caller's scoped `DbContext`, that handlers may be `internal`, and how shared-kernel JSON
  types are contributed once. See
  [Cross-module communication](https://elarion.wimmesberger.dev/docs/concepts/cross-module-communication#what-a-contracts-consumer-must-know).
- **Constraint violations as results: `IUnitOfWorkFailureTranslator`** (ADR-0003 amendment). `TransactionDecorator`
  offers an exception that ends its unit of work — from the handler, or from the commit, where PostgreSQL checks a
  `DEFERRABLE INITIALLY DEFERRED` constraint outside every `SaveChangesInterceptor` — to the registered translators;
  the first `AppError` one returns becomes the command's failed `Result` after the rollback, instead of an unexpected
  error. Without a translator nothing changes. `ResultInspection.TryCreateFailure<T>` builds a failed `Result`/`Result<T>`
  from generic code with an unconstrained response type. See
  [Persistence & transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#constraint-violations-as-results).
- **`[NoTransaction]`: a command without the framework's transaction.** `TransactionDecorator` stays off a handler
  marked with it, so a command whose work is outside the database (a test mail, a slow external call) no longer holds
  a pooled connection and a transaction for the whole call; the request stays an `ICommand`. See
  [Persistence & transactions](https://elarion.wimmesberger.dev/docs/concepts/persistence-and-transactions#commands-without-a-transaction).
- **Leased work: what a claim saw, and the lost-claim log line** (ADR-0073 amendment). `ClaimPendingAsync` returns
  `LeasedWorkClaimed<T>`, an `IReadOnlyList<T>` of the won rows with `Candidates` (how many rows the select found;
  zero means the queue is drained) and `GivenUp` (how many it gave up as exhausted, with or without `OnGivenUp`), so a
  pass loops `while (claimed.Candidates > 0)` without counting in a callback. `ILogger.LogFinalizeOutcome(outcome,
  queue, id)` writes the warning for a lost claim and the information line for an `Ineligible` row. See
  [Coordination](https://elarion.wimmesberger.dev/docs/capabilities/coordination#giving-up-guarding-the-outcome-and-shutting-down).
- **Who holds a permission: `HoldersOf` and `MembersOf` on the principal directory** (ADR-0095 amendment).
  `directory.HoldersOf("requests.handle")` lists the principals holding a permission through their own claims or a
  role's, each once, and `directory.MembersOf("Admin")` the members of a role — composable queries derived the same
  way as `WhereAuthorizedFor`'s, so an application's "who may be assigned" agrees with the principal. See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#who-holds-a-permission).
- **`QueryAuthorizers.RequireUserId<TEntity, TKey>()`**: every row, for an authenticated caller whose id parses as
  `TKey` — the precondition `AllOf(RequireUserId<Contact, Guid>(), AnyOf(…))` that keeps an unrestricted alternative
  from admitting a caller every `ForUser` alternative would deny. It inverts like `ForUser`.
- **`HttpContext.SeedElarionCurrentUser()`** seeds the request scope with `HttpContext.User`, as
  `UseElarionCurrentUser()` does, for an endpoint whose route group authenticates with its own scheme after the
  middleware ran. See
  [Current user](https://elarion.wimmesberger.dev/docs/capabilities/current-user#endpoints-that-authenticate-later).
- **Settings: deployment configuration under the stored value** (ADR-0078 amendment).
  `[Setting(FallbackConfigurationKey = "Email:Smtp:Host")]` makes the effective value the stored one, else the
  non-blank deployment value at that key, else the default, in the global scope; unlike `Pinnable` it never refuses a
  write, and a reset brings the deployment value back. The resolver reports it as
  `SettingSource.ConfigurationFallback`, `Watch` fires on configuration reloads, and the projection carries it at the
  setting's key. `ELSDEF008` reports a blank or malformed key, or one on a setting without the global scope. The
  settings page now says how to read your own write (through `ISettingsManager`; the projection follows after the
  commit). See [Settings](https://elarion.wimmesberger.dev/docs/concepts/settings#the-effective-value-resolver).
- **`SortMap`: sort by several keys** (ADR-0120). `sort=+city,-name` orders by `City`, then `Name` descending, then
  the last key's declared tiebreakers; a single key keeps its meaning. **Every existing `SortMap` now accepts up to
  three keys by default**, with no change to the handler: set `.MaxLevels(1)` on the builder to keep a list to one key,
  and update a handler description that names one sort key. The schema exports the cap as `maxSortLevels` next to
  `sortKeys`, and the generated client as `rpcMaxSortLevels['{method}']`, so a client reads how many keys it may
  combine instead of copying it. A sort combines at most three keys unless the builder sets `MaxLevels(n)`; a repeated or empty key, or a sort above the cap, is refused like an unknown key (`Apply`
  falls back to the default, `Validate` answers `paging.sort_key_unknown`). `Validate` takes an optional `message`
  function that words a refusal (`SortRefusal`: reason, key, allowed keys, cap), for an application that does not show
  English. A sort parameter of 200,000 keys is refused in 0.09 ms and 1.5 KB instead of 0.37 ms and 4 MB. See
  [Pagination](https://elarion.wimmesberger.dev/docs/capabilities/pagination#sorting-by-several-keys).

- **`Elarion.Typst`: required packages and a package-not-found error** (ADR-0093). `TypstOptions.RequiredPackages`
  (`@local/acme-documents:1.0.0`) makes the startup check refuse a deployment without the application's template
  package, like a missing executable; `TypstToolchain.HasPackage` runs the same test at render time. A compilation
  whose import names a package Typst cannot find throws `TypstPackageNotFoundException` (with `Package`, telemetry
  outcome `package_not_found`) instead of `TypstCompilationException`, so a missing package is no longer reported as a
  template defect. See [PDF documents](https://elarion.wimmesberger.dev/docs/capabilities/pdf-documents#startup-check).
- **Settings: `SettingValue<T>.IsStored`** (ADR-0078 amendment) is `true` only while the effective value is the
  stored one (`Source == SettingSource.Store`). `IsSet` stays `Source != SettingSource.Default`, so it is also `true`
  for a pin and for a value from the `FallbackConfigurationKey`; use `IsStored` to ask whether someone saved a value.
  See [Settings](https://elarion.wimmesberger.dev/docs/concepts/settings).
- **`Elarion.Typst`: asset and compiler conveniences.** `TypstAsset.IsValidName` and `TypstAsset.TryCreate` expose the
  asset-name rule, so a user-supplied name can be rejected with the application's own error; `TypstAsset.FromJson`
  serializes a second model into an asset the template reads with `json(assets.at("letterhead.json"))`;
  `TypstCompiler.Create(options, loggerFactory)` builds the compiler without a service collection, for tests that need
  their own executable, package directory or working directory. See
  [PDF documents](https://elarion.wimmesberger.dev/docs/capabilities/pdf-documents#several-models).
- **`ELMOD009` and `ELMOD010`: `DependsOn` cycles and unknown names are reported.** Modules that depend on each other
  (two modules injecting each other's contracts name each other for `ELMOD008`) are reported as `ELMOD009` (Info) with
  the order the bootstrapper chose; a `DependsOn` name no module carries is `ELMOD010` (Warning). A mutual dependency
  is allowed when each module needs the other. See
  [Modules](https://elarion.wimmesberger.dev/docs/concepts/modules#modules-that-depend-on-each-other).

### Changed
- **BREAKING: `withDecisions` throws `RpcDecisionCancelledError` when `ask` cancels.** It threw the decision error, so a
  caller could not tell a declined question from a failed call. The new error carries the `question` and the decision
  error as `cause`; code that recognised a cancel by `error.isDecisionRequired` checks for `RpcDecisionCancelledError`
  instead. Its first call also no longer adds an empty `decisions: []` to the params.
- **BREAKING: `TypstCompiler` is no longer `IDisposable`** (ADR-0093 amendment). Its `Dispose` only disposed a
  semaphore that holds no handle, so a test kit that creates a compiler per test with `TypstCompiler.Create` had
  nothing to release. Remove `using` from `using var compiler = TypstCompiler.Create(...)`; keep disposing each
  `TypstPdf`. `Create` runs no startup check, so `RequiredPackages` is not checked there: a test that needs the
  missing-package answer without the Typst binary asks `new TypstToolchain(options).HasPackage(...)`. See
  [PDF documents](https://elarion.wimmesberger.dev/docs/capabilities/pdf-documents#testing).
- **BREAKING: `IRequestValidator.HasMetadata(Type)`.** The validation seam answers whether it holds metadata for a
  type, so a caller outside the pipeline can tell "valid" from "never checked" (a disabled module answers `false`). The
  member is abstract: a custom `IRequestValidator` must implement it, answering `true` only for the types it checks.
- **The scheduler logs a routine run at `Debug`.** A run's start and successful completion moved from `Information` to
  `Debug`, and the completion line now carries the run's duration, so a job on a short interval no longer floods a
  console. The scheduler's lifecycle stays at `Information`, cancelled runs at `Warning`, failed runs at `Error`; an
  occurrence skipped because an earlier run still holds its slot (overlap, coalesced, per-job concurrency) now logs a
  `Warning`, and the database backend's claims purge logs at `Debug`. See
  [Scheduling](https://elarion.wimmesberger.dev/docs/capabilities/scheduling#operational-characteristics).
- **Web push subscription answers carry a specific code.** Every refusal of `WebPushSubscriptionService` (a malformed
  or disallowed endpoint, missing or invalid keys, a subscription the store refused) now carries
  `web_push.subscription_invalid` (`WebPushErrorCodes.SubscriptionInvalid`) instead of the generic `validation`, so a
  client branches on the code instead of the English message. The kind stays `Validation` (`400`). See
  [Web push](https://elarion.wimmesberger.dev/docs/capabilities/web-push).
- **BREAKING: `ToOffsetPageAsync` returns `OffsetPage<T>`** (ADR-0120). Offset lists get their own envelope: `Items`,
  a required `Total`, `HasNext` and `HasPrevious`, with `Map`, `MapAsync`, `Empty` (total `0`) and `ToPage()`. The
  generated TypeScript type of an offset list is `{ items, total: number, hasNext, hasPrevious }` instead of carrying a
  nullable total and two cursors that were always `null`. Change a handler's result from `Result<Page<T>>` to
  `Result<OffsetPage<T>>`, or call `.ToPage()` to keep the `Page<T>` wire contract. `Page<T>` stays the keyset
  envelope. See [Pagination](https://elarion.wimmesberger.dev/docs/capabilities/pagination).
- **BREAKING: `DavMember.Size` is `long?`** and no longer required, so a live collection's listing can leave the length
  unknown; `getcontentlength` is then not answered. A custom `IDavCollectionStore` still sets it; code that reads it
  handles `null`.
- **BREAKING (schema): the app-password user id is bounded to 256 characters** (`AppPasswordOptions.MaxUserIdLength`, the
  length Identity gives its keys), in `IAppPasswords.CreateAsync` (a longer id throws) and in the EF mapping of
  `elarion_app_passwords.user_id` (`text` becomes `varchar(256)` on PostgreSQL). Add a migration; it fails only if a
  stored user id is longer, which an Identity key never is.
- **`PROPFIND` accepts `Depth: 1,noroot` and `0,noroot`** (some clients send it), answering without the requested
  resource; before, it answered `400`. `Depth: infinity` stays `403 propfind-finite-depth`.
- **`Elarion.Contacts`: bounded results, vCard 2.1 escaping, URI values and payloads that are not files** (ADR-0110,
  amendment of 2026-11-27; spec 0005, FR-072–FR-089). Reading: `ContactReadOptions.MaxProperties` (1,000,000 lines in
  the whole file; `contact.too_many_properties_in_file`) and `MaxErrors` (10,000; further errors are counted in
  `ContactReadResult.OmittedErrorCount` and named by `contact.too_many_errors`) bound what a result holds; a card over
  `MaxPropertiesPerContact` keeps only its `FN`, `N`, `ORG`, `EMAIL`, `TEL` and `UID`. A vCard 2.1 value is read with
  2.1's escaping (only `\;`), and its property holds it in 3.0's: `N:C:\Daten` reads `C:\Daten` and its `Value` is
  `C:\\Daten`. `TYPE=INTERNET` reads as the new `ContactTypes.Internet`. A partial date (`1985`, `--04`) is
  `contact.partial_date`; a photo of another format is `contact.invalid_value` with the expected kind `photo-format`
  and the new `ContactError.MediaType`, which `contact.unreadable` also carries for a file that is not text. The first
  `PHOTO` that reads is the photo. `ContactPhone`, `ContactEmail`, `ContactAddress` and `ContactUrl` carry `LineNumber`
  and `Group` (ignored by equality). New: `ContactProperty.GetText`/`GetTexts`, `ContactPhoto.TryRead`,
  `ContactPhoto.TryFromData`, `ContactWriter.Write` and `ContactWriter.ToText` (synchronous), and
  `ContactWriteOptions.FoldLines` for QR and NFC payloads. Writing: `URL`, and a 4.0 `tel:` number (`VALUE=uri`), are
  written as URIs, not escaped as text; control characters other than the tab are left out of every value; an
  organization is `X-ABShowAs:COMPANY`; no line is folded inside an escape (in `Elarion.Calendars` too, which shares
  the folder). These change the bytes, and so the CardDAV ETag, of a stored card that holds an organization, a URL
  with `;` or `,`, a control character, the internet type or a long escaped line, once, when it is next published.
  See [Contacts](https://elarion.wimmesberger.dev/docs/capabilities/contacts).
- **BREAKING: `IRequestValidator.HasMetadata(Type)`.** The validation seam answers whether it holds metadata for a
  type, so a caller outside the pipeline can tell "valid" from "never checked" (a disabled module answers `false`). The
  member is abstract: a custom `IRequestValidator` must implement it, answering `true` only for the types it checks.
- **BREAKING: `TransactionDecorator` takes the failure translators.** Its constructor gained an
  `IEnumerable<IUnitOfWorkFailureTranslator>` parameter. The generated pipeline supplies it; code that constructs the
  decorator by hand (a test) passes `[]`.
- **BREAKING: `ClaimPendingAsync` returns `Task<LeasedWorkClaimed<T>>`** instead of `Task<IReadOnlyList<T>>`. The new
  type implements `IReadOnlyList<T>`, so `foreach`, `Count`, indexing and assignments to `IReadOnlyList<T>` compile
  unchanged; only code that names the old task type (a method group, an explicit `Task<IReadOnlyList<T>>`) changes.
- **BREAKING: `Elarion.Contacts`: parameters count against `MaxProperties`, and the writer spells `PREF` in upper case**
  (ADR-0110, second amendment of 2026-11-27; spec 0005, FR-090–FR-094). Each parameter value of a line now counts as
  one more line against `ContactReadOptions.MaxProperties`, so a file of lines with many parameters stops sooner with
  `contact.too_many_properties_in_file` (a real export of 10,000 contacts counts some 360,000, well under the
  1,000,000 default). New `ContactReadOptions.MaxParametersPerProperty` (100): a line with more parameter values is
  dropped with the new `contact.too_many_parameters`, and the card reads on. `ContactErrorCodes.IsStructural(code)`
  names the errors about a file's form; `contact.too_many_errors` is a file error of a complete read and is not one,
  so test `FileErrors` with it instead of for being empty (the earlier example `if (result.FileErrors.Count > 0)`
  refused complete reads). New synchronous `ContactWriter.Write(stream, cards)` and `ContactWriter.ToText(card)` for
  property lists, which write what `AddAsync(IReadOnlyList<ContactProperty>)` writes. The 3.0 writer spells the
  preferred flag `PREF` among the upper-case types (`TYPE=CELL,VOICE,PREF`, was `pref`), and leaves a tab or line break
  out of a URI (`URL`, a 4.0 `tel:` number) instead of throwing `ContactWriteException`. The `PREF` spelling changes
  the bytes, and so the CardDAV ETag, of a stored card with a preferred value, once, when it is next published. See
  [Contacts](https://elarion.wimmesberger.dev/docs/capabilities/contacts#limits-and-options).
- **BREAKING: `Elarion.CardDav`: a live address book may give its own property list, and needs no store**
  (ADR-0113, second amendment of 2026-11-27; spec 0007, FR-043–FR-046). `CardDavLiveContact` gains a constructor that
  takes the card's `IReadOnlyList<ContactProperty>`, written as vCard 3.0 in its order and spelling, so an application
  keeps its own card bytes; it is no longer a positional record (`Contact` is nullable, `Card` is new), so code that
  deconstructs it changes. An application whose address books are all live no longer needs
  `AddElarionWebDavEntityFrameworkCore` and its tables: `ICardDavPublisher` resolves the store on first use. See
  [CardDAV](https://elarion.wimmesberger.dev/docs/capabilities/carddav#live-address-books-contacts-filtered-per-viewer).
- **`Elarion.Calendars`: overrides, `EXRULE`, strict reads and more limits** (ADR-0109, amendment 2026-11-27). Of
  several overrides of one instance, expansion now keeps only the latest (highest `SEQUENCE`, then latest `DTSTAMP`);
  `CalendarExpandOptions.ResolveOverrideVersions = false` keeps them all. `SkipCancelled` (off by default) leaves out
  `STATUS:CANCELLED` items, a cancelled override removing its instance. `EXRULE` is read into
  `CalendarItem.ExceptionRules`, applied in expansion (never to `DTSTART`) and written back in the item's fixed property
  order, where it used to be an unmapped property written at the end. Repeated `BY` values count once, however many
  there are (`BYMONTH=1,1,1` is January). `CalendarRecurrence.LatestVersions(items)` returns the items without the
  override versions expansion drops, so an application that stores items keeps the version expansion keeps. New read options `MaxLines` (1,000,000), `MaxItems` (50,000, events
  and to-dos only) and `Strict` (refuses `COUNT` with `UNTIL`, skips values with control characters as
  `calendar.control_character`); `CalendarErrorCodes.IsStructural(code)` names the errors about a file's form and
  `IsLimit(code)` the ones that report a configured limit rather than a broken file.
  `CalendarRecurrence.Expand` and `CalendarReadResult.Expand` take a `CancellationToken`, and `ReadAsync` checks its token
  per item while mapping. See [Calendars](https://elarion.wimmesberger.dev/docs/capabilities/calendars#recurrences).

### Fixed
- **`Elarion.Calendars`: a rule that repeats a `BY` value more often than the part has values parses again.** The
  0.4.7 previews refused `RRULE:FREQ=DAILY;BYMONTH=1,1,…` with 101 items as `calendar.invalid_value`, although RFC 5545
  allows repeats and the rule means January, so an importer that refuses broken rules refused the whole file. Repeats
  are kept once whatever the list's length; the list is walked without an allocation per item (two million items parse
  in about 20 ms), and the reader's line limit bounds its length as `calendar.line_too_long`.
- **`Elarion.Calendars`: a file concatenated from several exports no longer loses calendars.** A byte-order mark before
  a later `BEGIN:VCALENDAR` made the line malformed and the calendar after it vanished; a mark at the start of a line is
  now nothing, as in `Elarion.Contacts`.
- **`[AllowedValues]` on a nullable member refused a request that left the member out, and listing `null` broke the
  build.** The BCL attribute looks `null` up as one more value, so `[AllowedValues(30, 90, 365)] int? Days` answered a
  request without `days` with a validation error. Like `[Range]`, the rule now applies to a present value only: the
  generated validation metadata adds `null` to the allowed values of a nullable member, and the exported JSON-RPC and
  MCP `enum` lists `null` too. `[AllowedValues(null, …)]` no longer makes the generated resolver fail with CS8600/CS8625
  in a nullable-enabled project. See
  [Validation](https://elarion.wimmesberger.dev/docs/concepts/validation).
- **A `GET` of a contact through the DAV host ignored `Accept`.** `MapElarionDav()` passed a fixed list of headers to
  the dispatcher without `Accept`, so a client that asked for vCard 4.0 got 3.0 through ASP.NET Core although the
  dispatcher converts; the host now passes it.
- **`Elarion.Contacts`: a 20 MB upload no longer holds 600–950 MB after a read.** Every property, parameter and error of
  the file stayed in the result, at 60 to 150 bytes per line however short; names, parameters and short values are now
  shared within a read and the result is bounded by `MaxProperties` and `MaxErrors`, so the same files hold 2–115 MB
  and no read holds more than about 200 MB at the defaults.
- **A `PROPFIND` that named `address-data` or `calendar-data` answered it empty in a `200` propstat.** A listed
  member's missing content read as empty content, so the property looked defined; now a `PROPFIND` that names it
  loads the content and carries the card or calendar data, at depth 1 for every member (a live address book is asked
  with `DavContentPurpose.Multiget`) and at depth 0 for one.
- **An application with only live address books failed dependency validation without the DAV store.**
  `ICardDavPublisher`'s default took `IDavCollectionStore` in its constructor, so `ValidateOnBuild` failed unless the
  EF store and its three tables were registered.
- **`Elarion.Contacts`: parameters per line were unbounded.** One 20 MB line of 6.6 million empty parameters read in
  2.4 s, held 120 MB and reported nothing; a 32 MB file of lines with four empty parameters of distinct names held
  430 MB, over the documented 200 MB. A line past `MaxParametersPerProperty` is now dropped without tokenizing the rest
  (0.07 s), and parameters count against `MaxProperties`, so the same file holds 103 MB.
- **`Elarion.Contacts`: a file concatenated from several exports no longer loses cards.** A byte-order mark before a
  later `BEGIN:VCARD` (UTF-8 or UTF-16) made the line unreadable and the card vanished without an error; a mark at the
  start of a line is now nothing.
- **`Elarion.Calendars` reads and expands hostile files in bounded time and memory.** Resolving a vendor-prefixed
  `TZID` was quadratic in its length (64 KB of `/a` took 3.1 s); it is now linear, tries only an id's last four
  segments, and a read refuses ids longer than `CalendarReadOptions.MaxTimeZoneIdLength` (128) as
  `calendar.unknown_time_zone`. The process-wide time-zone cache was keyed by the id as written and cached misses, so
  every distinct id of every upload stayed in memory (200 reads of a 100 KB id kept 39 MB); it now holds only zones the
  system knows, and the writer's `VTIMEZONE` cache only system zones. Expansion built every candidate of a period
  before filtering (a yearly rule with every second of a year allocated 2 GB) and walked monthly and yearly rules from
  `DTSTART`; the new `CalendarExpandOptions.MaxCandidates` (1,000,000) stops a series as candidates are built, and rules
  without `COUNT` skip ahead to the window for every frequency (582 ms and 2 GB became 23 ms and 64 MB).
- **The documented container build of `Elarion.Typst` failed in `mcr.microsoft.com/dotnet/sdk` images.** Their GNU
  tar unpacks the Typst `.tar.xz` only through the `xz` program, which the images do not install, so the build failed
  after the download with `xz: Cannot exec`. The targets now check for an unpacker before downloading and stop with an
  error that names the package to install (`apt-get install -y xz-utils`) or `ElarionTypstExecutable`, and the
  documented Dockerfile installs `xz-utils`. See
  [PDF documents](https://elarion.wimmesberger.dev/docs/capabilities/pdf-documents#containers).
- **A NativeAOT application with a body-bound `[HttpEndpoint]` published with trimming warnings.** The generated
  mapping resolved the request body's JSON metadata with a fallback to the reflection-based
  `JsonSerializerOptions.Default`, which made the publish report `IL2026` and `IL3050`. The fallback is gone; a missing
  type still fails at mapping time with the same message.
- **`InsertManyAsync` no longer repeats earlier rows once Npgsql auto-prepares the INSERT.** With `Max Auto Prepare`
  on, the batch reused one command and re-bound its parameters per row; after the statement was prepared, later rows
  went out with an earlier row's values, so distinct rows were dropped (or, with `ON CONFLICT DO NOTHING`, silently
  skipped and missing from the written count). Each row now runs its own command on the same prepared statement. See
  [SQL mapping](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#reads-and-writes).
- **A registered `[ResourceFilter]` in a module assembly had to be public.** The host bootstrapper named the filter
  class and its entity, so an `internal` one failed to compile in the host. The module's manifest generator now emits a
  public `{Filter}ElarionRegistration` for a non-public filter, and the bootstrapper registers the filter through it;
  public filters are registered as before. See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization).
- **A `[ClientTag("timeout", …)]` the generated client could not read was ignored without a sign.** The client fell back
  to its default timeout for the method. The build now refuses such a value as `ELRPC013` (Error): a positive number
  with `ms`, `s` or `m` (a bare number is seconds), at most 2147483647 ms. The generated client also ignores a zero or
  overlong value instead of aborting the request at once. A project that carries an unreadable tag no longer builds;
  correct the value. See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#timeouts-error-mapping-and-retries).
- **Modules in a `DependsOn` cycle, and the modules after them, were initialized in name order.** The bootstrapper
  appended every module it could not sort by name, so a module depending on a cycle could come before it, and a typo
  in `DependsOn` pushed a module and its dependents to the end. A cycle is now placed as one unit, after what it
  depends on and before what depends on it, its members Core first and then by name; an unknown name orders nothing.
  The order of an application without cycles or unknown names is unchanged. See
  [Modules](https://elarion.wimmesberger.dev/docs/concepts/modules#ordering-with-dependson).

## [0.4.6] - 2026-11-24

### Added
- **`QueryAuthorizers.Via`: a rule through an owner** (ADR-0095 amendment). `Via<Email, Contact>(e => e.Links.Select(l =>
  l.Contact), contactRule)` admits the rows with at least one owner the caller may access under the owner type's own
  rule; `Via<Email, Contact>(db.Contacts, (e, c) => e.Links.Any(l => l.Kind == "contact" && l.RecordId == c.Id),
  contactRule)` does the same for a `(kind, id)` pointer without a navigation. It is a building block: it composes in
  `AnyOf`/`AllOf`, the owner's rule is used as it stands, and `WhereAuthorizedFor` reads it, so "who may read this
  record" needs no hand-written mirror of an "assigned to a record the caller may read" rule. A row without an owner is
  not visible through it; `ownerOperation` asks the owner about another operation than the row's. See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#visible-through-an-owner-as-part-of-a-rule).
- **`WhereAuthorizedForAll`: who may access every row of a selection** (ADR-0095 amendment). The inverse of
  `WhereAuthorized` for a selection action ("whom may these e-mails be put in charge of"): the candidates related to
  all of the rows by the entity's rule, in one statement, and nobody for an empty selection. `WhereAuthorizedFor` still
  answers "at least one". See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#who-may-see-a-record).
- **`QueryAuthorizers.UnlessClaim`: a negated claim gate** (ADR-0095 amendment). `UnlessClaim("act", adminBypass)`
  grants its alternative only to callers without the claim, so one rule withdraws an administrator's bypass while the
  administrator views the application as another user. `UnlessClaim(type, value, then)` matches one value. Both deny an
  unauthenticated caller and are read by `WhereAuthorizedFor`. See
  [Resource authorization](https://elarion.wimmesberger.dev/docs/concepts/resource-authorization#withdrawing-an-alternative-for-a-session).
- **A streamed file decided after the pipeline** (ADR-0098 amendment). `ElarionStreamedFile.Deferred(async ct => …)`
  runs where the content runs and answers the file to serve — with its own name, type and entity tag — or an
  `AppError`, which is sent as the ordinary problem response because no byte is written yet. An attachment found only
  while parsing a stored message answers `404` and is read once. In process, `OpenAsync` answers the file or the
  refusal. See
  [HTTP endpoints](https://elarion.wimmesberger.dev/docs/capabilities/transports/http-endpoints#streamed-files-http-only-endpoints).
- **Upload policies: a larger staging limit for one kind of upload** (ADR-0106). `services.AddElarionUploadPolicy(
  "mail.eml", p => { p.MaxBytes = …; p.ContentTypes = […]; p.Authorize = (context, ct) => … })` registers a named
  policy; a client names it when it stages a file (`?policy=mail.eml&resourceId=…` on the direct endpoint, the `policy`
  and `resourceId` keys of the tus `Upload-Metadata`). Its limits replace the endpoint's for that upload, and
  `Authorize` checks the record the upload is for before the body is read (a refusal answers `404`). The generated
  TypeScript client's `uploadFile(file, { policy, resourceId })` sends both. See
  [Blob uploads](https://elarion.wimmesberger.dev/docs/capabilities/blob-uploads#upload-policies-a-larger-limit-for-one-kind-of-upload).

### Changed
- **The upload endpoints raise the request's body-size limit to their cap** (ADR-0106). When the server's limit is
  lower, the direct endpoint raises it to `MaxContentLength` (plus 1 MiB of form overhead for multipart) and a tus
  `PATCH` to the bytes the upload still lacks, so a cap above the server's default (Kestrel: about 28.6 MB) now works
  without raising the server's limit for every route. A higher server limit is kept. A multipart file part over the cap
  is now refused while it is read instead of after the whole form is buffered.

## [0.4.5] - 2026-11-23

### Fixed
- **`Unanswered` counted an answer whose option the decision does not declare** (ADR-0101). A handler that refused
  while `Unanswered(code, keys)` was not empty and then acted on each item's `Decision<TOption>` skipped an item
  answered with an undeclared option silently. The new `Unanswered<TOption>(code, keys)` counts an item as answered
  exactly when `Decision<TOption>(code, item)` returns an option, and `Unanswered(code, keys)` now counts only a
  `confirm` answer, as `IsConfirmed(code, item)` does. Both read the last answer for an item. **Breaking** for a
  handler that used `Unanswered` for a decision with options: it now asks again for every item answered with an
  option; add the option enum as the type argument.

## [0.4.4] - 2026-11-23

### Added
- **A member visible with any one of several permissions.** `[VisibleWith(AnyOf = [ElarionPermissions.Settings.Read,
  ElarionPermissions.Banking.Read])]` shows the member to a caller holding either; next to a constructor permission,
  `AnyOf` adds alternatives to it. `rpc-schema.json` exports such a member's `x-elarion-visible-with` as an array, and
  the generated TypeScript documents every alternative. `VisibleWithAttribute.Permission` is `null` when only `AnyOf`
  names the permissions; `Permissions` lists them all. See
  [Authorization](https://elarion.wimmesberger.dev/docs/concepts/authorization#members-only-some-callers-see).
- **Rules over three and four inputs** (ADR-0102). `Rule<TInput1, TInput2, TInput3, TResult>` and
  `Rule<TInput1, TInput2, TInput3, TInput4, TResult>`, created with `Rule.Create(…)`, behave like the one- and
  two-input rules: a compiled, cached delegate for memory, `Invoke` as the marker `Expand()` inlines, and
  `UseElarionRuleCheck()` refuses them unexpanded. The `Invoke` extensions on `Expression<Func<…>>` gain the same
  arities. A rule over several joined aggregates, or an aggregate and a date, no longer stays a hand-written
  expression with a compiled copy. See
  [Rules](https://elarion.wimmesberger.dev/docs/concepts/rules#rules-with-more-inputs).
- **`Expr.Expand(lambda)`** expands a lambda where it is written, for one to four inputs, with the types inferred from
  its parameters: a helper returns `Expr.Expand((Invoice invoice) => IsOverdue.Invoke(invoice, today))` instead of
  assigning the lambda to a typed local and calling `Expand()` on that. See
  [Rules](https://elarion.wimmesberger.dev/docs/concepts/rules#helpers-that-return-a-composed-expression).
- **Decision primitives for applications with their own call seam** (ADR-0101). The generated TypeScript client adds
  `decisionQuestion(method, error)`, which recognizes a question the method declares (also when a seam wrapped the
  `RpcError` as an error's `cause`), and `answerDecision(decisions, question, answer)`, which returns the request's
  `decisions` with the answer added, so a dialog kept as declarative state (a query library's mutation, the resend's
  failure shown inside the dialog) answers without a pending call. `withDecisions` is built on them and takes the
  generated client or any call function `(method, params, options?) => Promise<result>` (`RpcCall<M>`); existing calls
  compile unchanged. `RpcDecisionCode<M>` is now exported, next to the new `RpcMethodDecisionAnswer<M>` and
  `RpcDecisionAnswerOf<Q>`. See
  [Answering decisions](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#answering-decisions).
- **The schema states each request's decisions.** `rpc-schema.json` narrows the `decisions` member of an
  `IDecidingRequest` to the decisions its handler declares: per code an answer whose `code` is that code, whose `option`
  is one of its options (optional for a confirmation) and which names its `item` for a per-item decision. The generated
  `decisions` type follows it per method, so a request's description no longer has to list its decision codes. A
  regenerated client is stricter: answers built from plain strings need the declared literals (or `answerDecision`),
  and params validation rejects an undeclared code or option before sending. The server still reads an undeclared
  answer as no answer.
- **`DecisionAnswer.Confirming(code)` and `DecisionAnswer.Choosing(code, option)`**, with the per-item overloads
  `Confirming(code, item)` and `Choosing(code, item, option)`, build an answer in one line for a test or an in-process
  caller; `Choosing` spells the enum member as `Decision<TOption>` reads it (`OnlyHere` → `onlyHere`) and rejects a
  value the enum does not declare.
- **Upload refusals carry the limit as typed data** (ADR-0105). `upload.too_large` now answers with
  `UploadTooLargeData` (`maxBytes`, `length`), `upload.content_type` with `UploadContentTypeData` (`contentTypes`,
  `contentType`), so a client words the refusal in its own language and unit instead of showing the English message
  with the limit in bytes. A request that declares `[UploadLimits]` has `upload.not_found` and the code of each
  declared limit, with its payload, in its error contract without declaring them; the schema and the generated client
  type `error.data` per code. Drop your own `[ProducesError]` for those codes, or give it the payload type: a
  declaration of an upload code with another payload (or none) is the new warning `ELERR004`, because it would hide the
  typed data. See [Uploaded files](https://elarion.wimmesberger.dev/docs/capabilities/blob-uploads#passing-an-upload-to-a-handler).
- **Accepted file extensions for uploads.** `[UploadLimits(FileExtensions = [".xlsx", ".xls"])]` (and
  `UploadConstraints.FileExtensions`) accepts a file by the end of its stored name, case-insensitively, for formats
  whose content type a browser declares differently per system or not at all (`.xlsx`, `.vcf`, `.ics`). A file with
  another name answers the new code `upload.file_extension` with `UploadFileExtensionData` (`fileExtensions`,
  `fileName`). The extensions are exported as `x-elarion-file-extensions` (JSON-RPC schema, OpenAPI, `rpcLimits`) and
  checked by the generated client before the upload; an extension without its leading dot is `ELUPL001`.
- **`uploadFile(file, { method, member })` in the generated TypeScript client** checks a file against the declared
  limits of that method's upload member before uploading it, and throws `RpcUploadLimitError`, an `RpcError` with the
  code, message and data the server would answer. The method/member pair is typed from the new `rpcUploadLimits`
  export, which lists every upload member with its limits. The params schema's refinements carry the same code and
  limit as Zod issue `params`, for an error map in the application's language. See
  [Upload limits in the user's language](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#upload-limits-in-the-users-language).
- `IUploadedFiles.DeleteAsync` now documents that the PostgreSQL store saves the `DbContext` it shares with the
  handler, so it also writes the handler's tracked changes: call it after the handler's own save.

### Fixed
- **`[VisibleWith(ElarionPermissions.X.Y)]` hid nothing in the assembly that generates `ElarionPermissions`.** The
  catalog is emitted by another source generator, which the handler-registration generator cannot see, so the
  argument did not bind there, no `VisibilityDecorator` was attached and the member reached every caller with a green
  build. The generator now recognises `ElarionPermissions.Resource.Verb` and checks the generated constant, and reports
  any other permission it cannot read as the new error `ELAUTH005` instead of skipping the member. Rebuild to pick it
  up; `[VisibleWith("resource", Verbs.Read)]` was not affected.
- **`[FeatureGate(ElarionFeatureFlags.Names.X)]` was dropped in the assembly that declares the flag**, for the same
  reason, with only the `ELFEAT002` "no feature name" warning: the handler ran with the flag off. The gate is attached
  now; the decorator reads the names from the compiled attribute at run time.
- A `[RequireResource]` or `[FeatureVariant]`/`[ConfigurationVariant]` argument the generator cannot read is now an
  error (`ELAUTH006`, `ELVAR011`) instead of a skipped check or a misleading "blank" warning.

## [0.4.3] - 2026-11-22

### Added
- **A synchronous permission check** (ADR-0103). Inject `IPermissionChecker` and ask
  `permissions.Holds(ElarionPermissions.Banking.Read)` (or `Holds("banking", Verbs.Read)`, `HoldsAny`, `HoldsAll`)
  for a decision that is not a gate, instead of `currentUser.HasClaim("permission", "…")`. `AddElarionAuthorization()`
  registers `ClaimsPermissionChecker` (the configured `PermissionClaimType`; an unauthenticated caller holds nothing),
  and `ClaimsAuthorizer` now evaluates every `[RequirePermission]` through the checker, so a host that registers its
  own (for example administrators holding every permission) changes the gate and every in-code check together. The
  session snapshot adds the catalog permissions the checker grants beyond the claims. See
  [Authorization](https://elarion.wimmesberger.dev/docs/concepts/authorization#checking-a-permission-in-code).
- **Response members visible by permission** (ADR-0103). Mark a nullable member of a response record
  `[VisibleWith(ElarionPermissions.Banking.Read)]` (or `[VisibleWith("banking", Verbs.Read)]`) and the handler pipeline
  answers it as `null` for a caller who does not hold the permission, instead of each handler nulling it by hand. The
  generator finds marked members through nested records, structs, arrays, lists, read-only collections, `Page<T>`,
  `ElarionCreated<T>` and the derived types a base declares with `[JsonDerivedType]`, and emits a reflection-free copy; the new `VisibilityDecorator` sits just inside authorization,
  so cached and replayed answers are hidden per caller. `rpc-schema.json` exports `x-elarion-visible-with` on the
  member and the generated TypeScript documents it. New errors: `ELAUTH003` (a marked member is not nullable) and
  `ELAUTH004` (a shape the pipeline cannot copy). See
  [Authorization](https://elarion.wimmesberger.dev/docs/concepts/authorization#members-only-some-callers-see).
- **Asking the caller to decide** (ADR-0101). A handler declares a decision with
  `[RequiresDecision(code, Options = typeof(TEnum), PerItem = …, DataType = …)]` and asks with
  `AppError.DecisionRequired(code, message, data)`, a new `ErrorKind` (JSON-RPC `-32006`, HTTP `409`, gRPC
  `FailedPrecondition`). The request implements `IDecidingRequest` and carries the answers in one `Decisions` list of
  `{ code, item?, option }`; `IsConfirmed`, `Decision<TOption>` and `Unanswered(code, keys)` read it, so a per-item
  decision refuses while any item the server found is unanswered instead of skipping it. The schema exports each
  decision's options and `perItem`, and the generated TypeScript client gains `isDecisionRequired`,
  `ElarionErrorCodes.decisionRequired` and, for schemas that declare decisions, `withDecisions(client, method, params,
  ask)`, which asks the application's dialog with a typed question and resends with the answer. New error: `ELERR003`
  (decision options are not an enum). See
  [Results and errors](https://elarion.wimmesberger.dev/docs/concepts/results-and-errors#asking-the-caller-to-decide).
- **Rules: one expression for queries and memory** (ADR-0102). `Rule<TInput, TResult>` and `Rule<TInput1, TInput2,
  TResult>` in `Elarion.Expressions` (core, no EF dependency) hold a rule's expression: `rule.Expression` goes into a
  query, `rule.Invoke(entity)` runs a delegate compiled once and cached (the interpreter under NativeAOT).
  `Rule.Create(…)` infers the types. Inside another expression `rule.Invoke(x)` is a marker that `Expand()` (on an
  expression, or `query.Expand()` on an `IQueryable`) inlines recursively, so rules compose in filters and in normal
  constructor projections that EF Core translates; `Invoke` on an `Expression<Func<…>>` expands the same way.
  `Expr.Captured(value)` makes a value a parameter instead of a literal, `Expr.Inline(lambda, arguments)` inlines a
  lambda into a tree built at run time, and `Expr.AnyOf`/`AllOf`/`Not` combine predicates over one row (no predicates:
  `AnyOf` is always false, `AllOf` always true). The page also gives the recipe for an aggregate a rule uses several
  times: join it once and pass it as the rule's second input. `UseElarionRuleCheck()` (in `Elarion.EntityFrameworkCore`,
  on the context options) makes EF Core refuse a query that still invokes a rule because `Expand()` was forgotten,
  instead of running the rule on the client against an entity whose navigations were not loaded. See
  [Rules](https://elarion.wimmesberger.dev/docs/concepts/rules).
- **Previewable commands** (ADR-0104). A command whose request implements `IPreviewableRequest` (`bool Preview`,
  `string? PreviewFingerprint`) is its own preview: with `Preview` set it runs fully, its outcome is returned stamped
  with a fingerprint, and every database write is rolled back. A commit that sends the fingerprint back commits only
  when its outcome is unchanged; otherwise it rolls back and fails with `409`/`Conflict`, code `preview.changed`,
  carrying the new outcome as `data`. The outcome implements `IPreviewOutcome<T>` and must be deterministic for the
  same decision. The generator attaches the new `PreviewDecorator` just inside idempotency and outside the
  `[DecoratorList]`, implies `preview.changed` and `preview.unsupported` on the operation's error contract, and reports
  `ELPREV001` when the response is not a `Result<T>` with `T : IPreviewOutcome<T>`. `IUnitOfWork.SupportsRollback` (a
  default interface member, `false`; `true` for the EF Core and SQL-tier units of work) gates it: without a unit of
  work that rolls back, a preview answers `preview.unsupported` and the handler never runs. Ordinary calls pass
  straight through. See
  [Previewable commands](https://elarion.wimmesberger.dev/docs/concepts/previewable-commands).
- **Uploaded files as handler parameters** (ADR-0105). A handler takes a file staged through the direct-upload or tus
  endpoint as an `UploadedFile` member, a blob-id string on the wire, and reads, keeps or discards it through
  `IUploadedFiles` (`OpenAsync`, `CommitAsync`, `DeleteAsync`; registered by `AddElarionUploadedFiles` in
  `Elarion.Blobs`). It answers only a pending upload of the current user in an upload container and refuses everything
  else with the same `upload.not_found` error, so ids cannot be probed; `UploadConstraints` add `upload.too_large` and
  `upload.content_type`. The schema exports the member as a string marked `x-elarion-upload`, and the generated
  TypeScript client takes a `File`/`Blob` there, uploads it to the direct-upload endpoint before the call (client
  options `uploadFile` and `uploadUrl`), and exposes `rpc.$uploadFile(file)`, so a multi-step flow uploads once and
  passes the reference to every step. The blob-upload examples no longer hand a raw blob id to `IBlobStore` or
  `IBlobLifecycle`, which check no owner. `Elarion.Blobs` now references `Elarion.Abstractions`. See
  [Blob uploads](https://elarion.wimmesberger.dev/docs/capabilities/blob-uploads#passing-an-upload-to-a-handler).
- **Declared upload limits** (ADR-0100). `[UploadLimits(MaxBytes = …, ContentTypes = […])]` on an `UploadedFile` request
  member (or a collection of them) replaces repeating `UploadConstraints` at read time: the new `UploadLimitsDecorator`
  declares them for the request's files before the handler runs, and `IUploadedFiles` (now also
  `IDeclaredUploadConstraints`, from the same `AddElarionUploadedFiles`) checks them on every open and commit, on top of
  any constraints the call passes. `rpc-schema.json` exports them as `x-elarion-max-bytes` and `x-elarion-content-types`
  next to `x-elarion-upload` (the OpenAPI document too, on the member's own schema), and the generated params schema
  rejects a `File`/`Blob` that breaks them before uploading it, with the server's message. New errors: `ELUPL001` (a declaration on a member that holds no uploaded file, or
  without a valid limit) and `ELUPL002` (a declaration outside a handler's request). See
  [Blob uploads](https://elarion.wimmesberger.dev/docs/capabilities/blob-uploads#declaring-the-limits-on-the-member).
- **Typed limits, request presets, sort keys and constants in the generated client** (ADR-0100). The TypeScript
  generator emits `rpcLimits` in `rpc-schemas.ts`: every params member's numeric bounds (`maxLength`, `maxItems`,
  `minimum`, …) and upload limits by method and member path, as literal types, so a page shows "up to 10" from the
  server's `[MaxLength(10)]` instead of copying it. `[RequestPreset("toTransfer")]` on a static readonly field of a
  handler exports a named request under the method's `presets` (the members that differ from the request's defaults),
  offered as `rpcPresets['{method}'].{name}` typed as the method's params; the keys of the one `SortMap` a handler
  declares are exported as `sortKeys` and `rpcSortKeys`; and `[ClientConstants]` on a static class of a module exports
  its public constants as `constants.{module}.{name}` and `rpcConstants`, literal types, registered by the module's
  generated services. The schema tool hands the exporter the host's handler types (`JsonRpcSchemaExportOptions.HandlerTypes`)
  and the modules' `ModuleClientConstants` (`ClientConstants`). A schema without constraint keywords or declarations
  generates byte-identical output; `rpc-types.ts` and `rpc-client.ts` never change. New errors and warning:
  `ELRPC006`–`ELRPC008` (presets), `ELRPC009`–`ELRPC011` (constants), `ELRPC012` (a handler with several sort maps
  exports no sort keys). See
  [TypeScript client](https://elarion.wimmesberger.dev/docs/capabilities/transports/typescript-client#limits-presets-sort-keys-and-constants).

### Fixed
- **No actor call runs on an activation after its snapshot conflict.** After a turn failed with
  `ActorSnapshotConcurrencyException`, its activation still ran the calls queued behind that turn, and could run the
  caller's own next call, from memory that held the failed write: they read state that was never committed, and a
  store that reported a conflict without moving its version let the next write commit it. Those calls now run on the
  fresh activation, which reloads the snapshot. See
  [Conflict recovery](https://github.com/swimmesberger/Elarion/blob/v0.4.3/docs/concepts/actors/state-and-placement.mdx#conflict-recovery).
- **Schemas of uploaded files and file lists.** The OpenAPI document described an `UploadedFile` member as an opaque
  schema; it is now a string marked `x-elarion-upload: true`, as in `rpc-schema.json`. A list of `ElarionFile` exported
  to `rpc-schema.json` without `items`; it now carries the file envelope, so the generated client converts each item. A
  list of `UploadedFile` had no `items` in the OpenAPI document; it now has the marked string.

### Changed
- **The direct-upload cancel and download routes answer `404` for a committed blob.** `DELETE {prefix}/{id}` and
  `GET {prefix}/{id}` (`MapElarionBlobUploads`, `MapElarionBlobDownloads`) checked the owner but not the state, so an
  uploader could still delete a blob a handler had committed to a record (breaking the record) or keep reading it
  after losing access to the record. They now serve pending blobs only; serve a committed blob through the record's
  own authorized endpoint.
- **Breaking: `ErrorKind` gains `DecisionRequired`** (ADR-0101). The existing kinds keep their values; an exhaustive
  `switch` over `ErrorKind` in an application gets a new case (it maps to HTTP `409` and JSON-RPC `-32006`).

## [0.4.2] - 2026-11-21

### Added
- **Streamed files from HTTP-only handlers** (ADR-0098). An `[HttpEndpoint]` without `[Handler]` can respond with
  `Result<ElarionStreamedFile>`: content written to the response body after the pipeline has run, so a stored blob or
  an archive built on the fly streams without buffering while `[RequirePermission]`, the module's feature gate,
  validation and the declared errors still apply. `ElarionStreamedFile.FromStream(stream, contentType, owner)` (the
  stream and its owner, such as a `BlobDownload`, are disposed with the response) and `FromWriter((body, ct) => …)`.
  The file states `Content-Disposition` (`FileDisposition.Attachment`, the default, or `Inline`, with its UTF-8 file
  name), a strong `ETag` (`EntityTag`; a matching `If-None-Match` answers `304`), `Last-Modified` and `Cache-Control`.
  A writer's body holds the few synchronous writes `ZipArchive` makes while disposing an entry, so the async ZIP APIs
  work without `AllowSynchronousIO`; a failure after the first byte aborts the connection. New errors: `ELRPC005` (a
  `[Handler]` responds with a streamed file) and `ELHTTP007` (an `[Idempotent]` or `[Cacheable]` handler does). See
  [HTTP endpoints](https://elarion.wimmesberger.dev/docs/capabilities/transports/http-endpoints#streamed-files-http-only-endpoints).
- **Blob content hash** (ADR-0099). The PostgreSQL and Azure stores compute the SHA-256 of the content while
  `SaveAsync` streams it, exposed as `BlobMetadata.ContentSha256` (64 lower-case hex characters), so duplicate
  detection and entity tags need no second read. `IBlobStore.GetContentSha256Async(blobRef)` answers for every blob,
  hashing the content once when none is recorded (older blobs, Azure staged uploads). See
  [Blob storage](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage#content-hash).
- **Several rows or advisory keys in one order.** `db.LockRowsAsync<TEntity, TKey>(ids, options)` and
  `db.AdvisoryLockAllAsync(scope, keys)` lock each member of a set once, in ascending key order (strings ordinally),
  so commands that lock overlapping sets wait for each other instead of deadlocking. See
  [Row and advisory locks](https://elarion.wimmesberger.dev/docs/capabilities/coordination#several-rows-or-keys).

### Changed
- **Breaking: `stored_blobs` gains a `content_sha256` column.** EF applications using `UseElarionBlobStorage` (or
  `[GenerateElarionBlobStorage]`) add a migration after upgrading (`dotnet ef migrations add UpgradeBlobStorage`);
  without it every query of `stored_blobs` fails on the missing column. Existing rows keep `null`.
- **The Azure blob store stages 4 MiB blocks itself** to hash the content on the way: content up to one block is one
  Put Blob, larger content is staged block by block and committed with its hash, using one buffer per save instead of
  the SDK's parallel block upload.
- **Every framework file response carries `X-Content-Type-Options: nosniff`**: `ElarionFile` and streamed-file
  responses and the blob upload, cancel and download endpoints. `ElarionHttpResults.ToFileResult` now returns a
  wrapper around the ASP.NET bytes result.
- **Blob transfer options go through the options pattern.** `AddElarionBlobUploads` and
  `AddElarionResumableBlobUploads` register their `configure` action with `services.AddOptions<T>()`, and the plain
  `BlobUploadEndpointOptions`/`ResumableBlobUploadOptions` singletons the endpoints resolve are the `IOptions<T>`
  value. An application reading `IOptions<BlobUploadEndpointOptions>` (for the route prefix, say) no longer gets the
  defaults, and `services.Configure<T>(…)` reaches the endpoints. A second `AddElarion…Uploads` call now adds its
  configure action instead of being ignored.

## [0.4.1] - 2026-11-21

### Added
- **`Elarion.Typst`: PDF documents with Typst** (ADR-0093). `ITypstCompiler` runs the pinned Typst CLI in a fresh,
  sandboxed workspace per document. The workspace holds a generated `main.typ` that calls an entry point of the
  application's Typst package with the parsed `data.json` and a dictionary of asset bytes. The compiler bounds
  concurrency and time, kills the process tree on timeout or cancellation, keeps fonts deterministic, and returns the
  PDF as a self-deleting stream (`TypstPdf`) for a blob store or an `ElarionFile` response. The package's
  `buildTransitive` targets download the pinned, checksum-verified Typst binary once and copy it into every
  executable that references the package, for that executable's runtime identifier, including test projects. They
  also copy the application's package and font tree (`ElarionTypstAssetsDirectory`). A startup check refuses to
  start, or warns, when the toolchain is incomplete. `TypstImage` passes only complete pictures in formats Typst can
  decode, and `TypstTelemetry` records compilation and queue durations by outcome. Entry points can take named
  arguments (`TypstSource.WithArgument`, emitted as escaped Typst literals), and
  `AddElarionTypst(configuration.GetSection("Typst"))` binds the options through the source-generated binder. On .NET
  11 the Typst process uses the new process APIs: `KillOnParentExit`, no inherited handles, a null standard input,
  `RunAndCaptureTextAsync`, and the terminating signal in the diagnostics. See
  [PDF documents](https://elarion.wimmesberger.dev/docs/capabilities/pdf-documents).
- **Resource authorization: one rule for the list, the point check and the complement** (ADR-0095).
  - `AddElarionResourceFilterCheck<TDbContext, TEntity, TKey>(e => e.Id)` (`Elarion.Authorization.EntityFrameworkCore`)
    makes `[RequireResource(typeof(TEntity))]`, and an injected `IResourceAuthorizer`, check a record through the
    entity's registered `IQueryAuthorizer<TEntity>`: one `EXISTS` over the predicate the list query uses, for the
    requirement's operation. Owner, sharing, bypass and composed alternatives apply; a missing row is denied like a
    hidden one; the grants table is not required. A per-type check is a keyed `IResourceAuthorizer` (key: the resource
    `Type`, `ResourceTypeAuthorizer.Find`), and the default and grants backends route to it.
  - `QueryAuthorizers` building blocks that fail closed for unauthenticated callers: `Rows`, `Unrestricted`,
    `ForUser<TEntity, TKey>((row, userId) => …)` (also denies an id that does not parse; the id is sent as a
    parameter), the gates `When`, `WhenPermission`, `WhenRole`, and `ForOperations`, which denies every operation it
    does not list. `AnyOf`/`AllOf` drop alternatives that deny the caller from the predicate.
  - `WhereNotAuthorized(authorizer, user)`: the rows a caller may **not** access, as a query.
  - `[ResourceFilter(Register = false)]` marks a generated filter as a building block of a composed rule; it is neither
    published nor registered. `[ResourceFilter(BypassRole = "…")]` lifts the grant rules for members of a role, with
    the tenant scope kept, as `BypassPermission` does.
  - `AuthorizationOptions.DefaultPermissionClaimType`.
- **Who may access a record: `WhereAuthorizedFor`** (ADR-0095).
  `candidates.WhereAuthorizedFor(rows, authorizer, directory)` restricts a set of principal ids to those who may
  access at least one of the rows — mention candidates, notification recipients — from the rule the list filter
  applies, in one statement. A rule is read as a relation between a row and a principal id
  (`IPrincipalQueryAuthorizer<TEntity>`), which every `QueryAuthorizers` building block and the generated
  `[ResourceFilter]` (owner, bypass permission and role, user and role grants) provide. The answer is complete or
  refused: a rule containing `QueryAuthorizers.From`, `QueryAuthorizers.When`, a hand-written authorizer or a
  tenant-scoped generated filter throws `NotSupportedException` naming that part. Roles and claims come from an
  `IPrincipalDirectory<TKey>`; `AddElarionIdentityPrincipalDirectory<TDbContext, TRole, TKey>()`
  (`Elarion.EntityFrameworkCore.Identity`) reads them from the Identity tables, and a host that adds roles or claims
  while it builds the principal registers its own.
- **`ELMOD007`** (warning): an entity has more than one registered `[ResourceFilter]`, so an injected
  `IQueryAuthorizer<TEntity>` would be only one of them.

### Changed
- **The generated `[ResourceFilter]` registration no longer replaces an `IQueryAuthorizer<TEntity>` the application
  registered** (`TryAdd`). A composed authorizer registered in a module's `ConfigureServices`, or in the host before
  `AddElarion`, is now the one that resolves; registering it after `AddElarion` keeps working. **Breaking** for an
  application that registered its own authorizer first and relied on the generated filter replacing it.

- `Elarion.EntityFrameworkCore.Identity` references `Elarion.Abstractions` (for `IPrincipalDirectory`); it stays free
  of the ASP.NET shared framework.

### Fixed
- The grants-backed `[RequireResource]` check formats a numeric resource id with the invariant culture, like the
  `[ResourceFilter(Shared = true)]` predicate it must agree with; under a culture with another negative sign a
  negative id matched no grant.

## [0.4.0] - 2026-11-16

### Added
- **.NET 11 support.** Every runtime package now ships `net10.0` and `net11.0` builds. A .NET 10 application keeps
  a supported line; a .NET 11 application gets assets built against .NET 11: the `Microsoft.Extensions` abstractions
  that .NET 11 includes in the shared framework are no longer package dependencies, and packages on the .NET release
  train resolve to their 11.x majors (`Microsoft.OpenApi` 3.x under `Elarion.AspNetCore.OpenApi`). The Entity
  Framework Core packages stay on EF Core 10 for both frameworks until the Npgsql EF Core 11 provider is released.
- **Request validation on .NET 11** (`Elarion.Validation`). `Microsoft.Extensions.Validation` 11 no longer exposes
  its validation walker, so the `net11.0` build carries an adaptation of it (MIT, see `THIRD-PARTY-NOTICES.md`), and
  the generated module resolvers bind to whichever walker the application's framework provides. On .NET 11 the
  walker also runs `AsyncValidationAttribute` and `IAsyncValidatableObject`; they run before the transaction, so keep
  database checks in the handler.
- **`ELVAL003`** (warning): a handler's request graph has an `AsyncValidationAttribute` or an
  `IAsyncValidatableObject`. They are enforced, but in the validation decorator, before the handler's transaction, so
  a database or service lookup there is a time-of-check/time-of-use race; the warning names each async validator.
- **C# union contracts (.NET 11).** A union-typed request or response property is exported as `anyOf` (System.Text.Json
  11) and the TypeScript client generator maps it to a TypeScript union and a Zod `z.union` (object cases as
  `z.strictObject`, mirroring `JsonUnionTypeStructuralClassifier`). Request validation walks into the active case:
  the case types' attributes are enforced at the property's own path. Local `$ref` pointers may now index arrays.
- **`Elarion.AspNetCore.SchemaGeneration` ships one schema tool per framework** (`tools/net10.0`, `tools/net11.0`)
  and picks the one matching the application's `TargetFramework`, as the tool loads the application in-process.
- **`ResultInspection`** (`Elarion.Abstractions`): `IsSuccess`, `IsFailure` and `TryGetError` inspect a generic
  response for the result pattern without boxing a struct `Result<T>`. The built-in decorators and `HybridHandlerCache`
  use it; an inline `response is IResultLike { … }` boxes the result on every call inside a method compiled with .NET 11
  runtime async.
- **The net11 build compiles with runtime async** (ADR-0092): handler dispatch is faster with the same or fewer
  allocations — synchronous and suspending — and live stack traces show the real handler and decorator chain.
  `ElarionRuntimeAsync=false` builds with compiler state machines; `ELARION_BENCH_RUNTIME_ASYNC=compare` benchmarks both,
  and `HandlerPipelineBenchmarks`/`ActorCallBenchmarks` gained suspending-handler and awaited-call arms.

### Changed
- CI builds and packs both frameworks but runs the test suite on `net11.0` only.
- Building the repository requires the .NET 11 SDK (and the .NET 10 runtime for the `net10.0` tests). The samples
  target `net11.0`. Dependencies updated to their latest patch/minor releases (Aspire 13.6, gRPC 2.85, OpenTelemetry
  1.21, ModelContextProtocol 2.4, Azure.Storage.Blobs 12.30, Testcontainers 4.16, .NET 10 packages 10.0.15).

## [0.3.2] - 2026-10-25

### Security
- **Web Push subscribe no longer lets a user take over another user's endpoint** (`Elarion.WebPush`,
  `Elarion.WebPush.EntityFrameworkCore`). The upsert by endpoint reassigned the owner unconditionally, so a signed-in
  user who learned someone else's push endpoint could post it with their own keys: the victim's device received
  payloads it could not decrypt, and the victim's notifications stopped. An existing endpoint is now updated only for
  its owner, or for another user presenting the stored `auth` secret (the same browser signed in under another
  account). The guard sits in the store's single `INSERT … ON CONFLICT … DO UPDATE … WHERE` statement, and in
  `InMemoryPushSubscriptionStore` behind a compare-and-swap, so concurrent subscribes cannot race past it. A refused
  subscribe writes nothing and returns the same `Validation` error (HTTP `400`) as an invalid subscription.
  **BREAKING:** `IPushSubscriptionStore.UpsertAsync` returns `ValueTask<bool>`, whether the row was written; a custom
  store must apply the same guard atomically.

## [0.3.1] - 2026-10-25

### Removed
- **BREAKING: entity lifecycle events** (`[PublishLifecycleEvents]`, `EntitiesDeleted<TEntity>`,
  `AddElarionEntityLifecycleEvents<TDbContext>()`), introduced in 0.3.0 (ADR-0090 supersedes ADR-0088). They existed
  to clean up `(kind, id)` soft references, which is the polymorphic-association anti-pattern. Every case has a
  database pattern with stronger guarantees: a foreign key; an exclusive arc (one nullable foreign key per owner kind
  plus `CHECK (num_nonnulls(...) = 1)`); a table per kind (TPC); a shared identity table; or per-owner delete
  triggers while migrating an existing table. To migrate, replace the marked entity's `EntitiesDeleted<T>` consumers
  with one of these and remove the registration. Across bounded contexts, publish an integration event from the
  owner's delete.

### Added
- **Polymorphic references** concept page: which relational pattern to use for data that attaches to records of many
  kinds, what each one guarantees, the row-lock recipe that replaces a foreign-key check, and where side effects
  outside the database belong.
- **Unenforced locks for unit-test contexts** (ADR-0087 amendment). `UseUnenforcedElarionLocks()` on a test context's
  `DbContextOptionsBuilder`, for example EF InMemory or SQLite, makes `LockRowAsync`, `AdvisoryLockAsync` and
  `TryAdvisoryLockAsync` lock nothing and skips the provider and transaction checks. Handler tests that only pass
  through a lock keep running. Keys and scopes are still validated, and `LockRowAsync` still reports a missing row.
  Contexts without the opt-in still fail closed, and a PostgreSQL context with it throws.
- **`LockRowAsync` past query filters.** The new `RowLockOptions` overload carries the mode and `IgnoreQueryFilters`,
  so a writer that deliberately changes rows its filters hide (an archived tenant) finds and locks them.

### Fixed
- **The handler cache no longer serves one tenant's results to another** (`Elarion.Caching`). Keys and tags carried
  only the request and the user, and a cache hit skips the handler and with it the tenant read filter of ADR-0075: a
  `[Cacheable(Scope = HandlerCacheScope.Global)]` query over tenant-scoped rows answered every tenant with the first
  tenant's rows, and a `CurrentUser` entry followed a user from one tenant into the next. With `ITenantContext`
  registered, the hashed tenant in scope is now part of every key and tag. A system scope caches in a namespace of
  its own, and a scope with no tenant resolved is not cached (the outcome is `bypass-no-tenant`). `[CacheInvalidate]`
  inside a tenant evicts that tenant's entries for every user, plus entries cached under a system scope, and leaves
  other tenants' entries cached; from a system scope or with no tenant it evicts every tenant. Hosts without tenant
  scoping keep the same keys and tags. In a tenant-scoped host, entries written by an earlier version are never read
  again and expire on their own.

## [0.3.0] - 2026-10-25

### Added
- **One answer for unexpected exceptions on every transport** (ADR-0086). `ConfigureElarionUnexpectedErrors(o => …)`
  sets the message and the support reference that JSON-RPC, MCP and generated `[HttpEndpoint]` routes answer for an
  exception that escaped the handler pipeline; the defaults are `Internal error` and the current trace id. Each
  transport catches outside every decorator, so an exception from the authorization, validation, audit or
  observability decorator gets the same answer, and logs it with the reference. The reference travels in its own
  field — `error.data.reference` (`RpcErrorData.Reference`) on JSON-RPC, the tool result's structured content
  `{ code, reference }` on MCP (with `ElarionMcpOptions.IncludeErrorDetails`, the default), the `reference`
  ProblemDetails member on HTTP — and the generated TypeScript `RpcError` exposes it as `reference`.
  `UnexpectedErrorOptions.LeaveToHost` hands chosen exceptions on generated HTTP routes to the host's exception
  handling instead (the developer exception page, an `IExceptionHandler` mapping one to its own status).
- **Per-method requirements, read-only flags and client tags in the RPC schema** (ADR-0085). Each method exports
  `requires` (`anonymous`, or `authenticated` with the required `permissions` and `roles`, and `serverChecks` for
  policy, claim and resource requirements), `readOnly` for an `IQuery` request, and `tags` from the new
  `[ClientTag(key, value)]`. They are computed at compile time from the handler's declarations, including the
  authentication an `[ElarionAuthorizationDefaults]` in scope requires, and carried on `HandlerRoute.Client`
  (`HandlerClientMetadata`). The TypeScript generator emits `rpcMethodInfo`, and
  `@swimmesberger/elarion-contributions` adds `canCall(info, capabilities)` for gating actions without repeating
  permission lists.
- **`AuthorizationContext.HandlerType`** and `GetHandlerAttribute<T>()`: global authorization rules and named policies
  see the concrete handler being authorized (`null` on the client-event subscription path), so a rule can key off a
  handler marker. Carried on `AuthorizationRequirements.HandlerType`.
- **`SortMap<T>.Validate(sort)`** answers an unknown sort key with a field-keyed validation error
  (`paging.sort_key_unknown`, `PagingErrorCodes.SortKeyUnknown`) instead of the silent fallback, and
  **`SortMap<T>.Keys`** lists every allowed key with the direction a bare key applies. The pagination docs now spell
  out `key` / `+key` / `-key`: a bare key means the key's declared direction.
- **`Page<T>.Map(selector)`** and the batched **`Page<T>.MapAsync(selector, ct)`** project a page's items while
  keeping its cursors, flags and total.
- **Leased work rows: give-up, guarded finalize, batch release and projection** (`Elarion.EntityFrameworkCore.LeasedWork`).
  `LeasedWorkClaim.Exhausted` with `GiveUp` and `OnGivenUp` finalizes rows that have used up their attempts at claim
  time instead of returning them; `FinalizeClaimAsync(id, lockId, LeasedWorkFinalize<TRow>, ct)` applies its setters
  only while `StillEligible` holds and returns `Finalized`, `Ineligible` or `ClaimLost`; `ReleaseClaimsAsync(ids,
  lockId, update, ct)` gives a batch back in one statement with setters that undo the claim's bookkeeping; and
  `ClaimPendingAsync(claim, select, ct)` returns the won rows projected in the same query.
- **Resource authorization composes** (ADR-0089). `[RequireResource(DenyAs = ResourceDenial.NotFound)]` answers a
  denial like a missing record (`404`, `not_found`, `AuthorizationOptions.ResourceNotFoundMessage`) and declares
  `not_found` in the operation's error contract; `[ResourceFilter(BypassPermission = "contacts.manage")]` lifts the
  owner and sharing rules for that permission's holders while the tenant scope still applies; `WhereAuthorizedVia(ownerKey, owners, ownerId, authorizer, user)`
  filters notes or files by their owner's visibility in the same SQL statement; and `QueryAuthorizers.AnyOf`/`AllOf`/
  `From` add an application rule (sharing through a membership table) to a generated filter.
- **Entity lifecycle events for soft references** (`Elarion.EntityFrameworkCore`, ADR-0088). Mark an entity
  `[PublishLifecycleEvents]` and register `AddElarionEntityLifecycleEvents<TDbContext>()`: every save that deletes its
  rows — tracked, or through a database cascade from another row, queried before the `DELETE` — publishes
  `EntitiesDeleted<TEntity> { Ids }` on the inline domain-event plane, so the module that owns notes or files on those
  records removes them with a `[ConsumeEvent]` in the same unit of work, to a fixed point. A consumer may save (a reused
  delete command) inside a transaction without republishing. `ExecuteDelete` that deletes rows reaching a marked entity
  and the synchronous `SaveChanges` of such a deletion are refused, as are hierarchies on a cascade path and contexts
  not resolved from the consumers' scope. The EF Core page documents the order of Elarion's interceptors, and a wrong
  order throws when the first context is built.
- **Transaction-scoped row and advisory locks** (`Elarion.EntityFrameworkCore.UnitOfWork`, ADR-0087):
  `db.LockRowAsync<TEntity>(id, RowLockMode)` locks one row (`FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`,
  `FOR KEY SHARE`; table and key column from the EF model), and `db.AdvisoryLockAsync(scope, key)` /
  `TryAdvisoryLockAsync` take `pg_advisory_xact_lock` on one documented key scheme,
  `hashtextextended('scope:key', 0)` (`AdvisoryLockKey`, with the `elarion.` scopes reserved). Both refuse to run
  outside a transaction and on any provider other than PostgreSQL.
- **Renewing an expired authenticating-proxy session** (`@swimmesberger/elarion-pwa`): `createSessionRenewal()` returns
  a `fetch` for the generated JSON-RPC client and an `eventSource` factory for the generated client-events client.
  Behind Cloudflare Access, Google IAP or oauth2-proxy an API call after the proxy's session expired used to follow the
  redirect to the proxy's login page and fail as a CORS error, indistinguishable from being offline, and the event
  stream failed silently. The `fetch` now sends `X-Requested-With: XMLHttpRequest` and `Accept: application/json`
  (which make those proxies answer `401`) with `redirect: 'manual'`; the event stream probes its own URL with the same
  headers when it reports an error. A `401` or a redirect reloads the page once, which lets the proxy renew the
  session — guarded in `sessionStorage` to one reload a minute, after which `onSignedOut` runs instead. See
  *Renewing an expired proxy session* in the PWA docs.

### Changed
- **`MapElarionEndpoints` returns a `RouteGroupBuilder`.** Every module and `[HttpEndpoint]` route is mapped inside
  one prefix-less group, so `app.MapElarionEndpoints(cfg).RequireAuthorization()` guards all Elarion endpoints at once.
  Module `MapEndpoints`/`ConfigureEndpointGroup` hooks receive that group.
- **Generated routes of `[AllowAnonymous]` handlers carry `.AllowAnonymous()`** (declared or inherited), so a host
  `FallbackPolicy` or a group-wide `RequireAuthorization()` leaves them open, as the handler pipeline does. No
  authorization metadata is inferred for guarded handlers.
- **Generated `[HttpEndpoint]` routes catch unexpected exceptions** and answer the configured `500` ProblemDetails
  (`code: "internal"`, `reference`) instead of letting them reach the host's exception-handling middleware.
- **Exported request patterns are anchored.** `[RegularExpression]` matches the whole value on the server, so an
  unanchored pattern exports as `^(?:…)$` in request schemas (patterns anchored at both ends stay byte-identical), and
  the generated Zod client rejects what the server rejects. **`[Required]` on a request string is exported as
  not-blank** — a lookahead on the same `pattern` — so it is the way to say "not blank" without a custom attribute.
  Result and event schemas keep the pattern as declared and get no not-blank lookahead: the client parses results, and
  a stored value from before a constraint must not fail a read. Two edges remain: `[RegularExpression]` accepts an
  empty string on the server while the anchored pattern rejects it, and a top-level alternation whose first branch
  matches a prefix (`a|ab` on `"ab"`) fails on the server but passes the anchored pattern. Regenerate schemas and
  clients.
- The JSON-RPC dispatcher no longer includes the exception message in its internal-error answer in `DEBUG` builds.
- **`[GenerateDbSets]` keeps mass nouns singular.** An entity ending in `Data`, `Metadata`, `Information`, `Info`,
  `Equipment` or `Feedback` (`ImageMetadata`) gets a `DbSet` of the same name instead of `ImageMetadatas`; rename usages
  of the old property. **EF derives the conventional table name from the `DbSet`**, so such an entity without an explicit
  `ToTable` now maps to `ImageMetadata` instead of `ImageMetadatas` (a snake-case naming convention follows:
  `image_metadata`). Add a migration renaming the table, or keep the old name with `ToTable("ImageMetadatas")`.
- **The scheduler's and device pairing's advisory locks use reserved scopes.** They locked the bare job name and
  device id, which an application key could share; they now lock `elarion.scheduler.job:<job>` and
  `elarion.devices.pairing:<device>`. For this release they also take the old key after the new one, so a rolling
  upgrade keeps old and new nodes serialized (see ADR-0087).

### Fixed
- **`[Idempotent]` answers carry their declared codes.** A missing key, a key in progress and a reused key answered
  with the generic `validation`, `conflict` and `business_rule` codes although every idempotent operation declares
  `idempotency.key_required`, `idempotency.in_progress` and `idempotency.key_reused`.
- **The generated client-events client reopens a connection the `EventSource` gave up on.** The platform
  `EventSource` stops retrying for good when an answer is not a 200 event stream — a `401` or a login page after the
  session expired, a `502` while the server restarts — and the client never noticed, so live updates stopped until
  the page was reloaded. It now reopens such a connection with a backoff (1 s doubling to 30 s, reset by every
  `elarion.connected`, configurable with `reconnectDelay`), and the reopened connection fires `onConnected`.
  `ElarionEventSourceLike` gained an optional `readyState`; a custom source without it keeps the previous behavior.

## [0.2.21] - 2026-10-24

### Added
- **Fixed identity for deployments without an authenticating proxy** (`Elarion.AspNetCore.ProxyIdentity`):
  `ProxyIdentity:Fixed:Enabled=true` with a `Fixed:Subject` (plus optional `Email`, `Name`, `Groups`, `Roles`) signs
  every request in as that one user, in any environment, for an instance whose network is its access control. Unlike
  the Development stand-in it has no user, roles or groups switches, so a visitor cannot change who they are or raise
  their roles. It uses its own issuer (`ProxyIdentityDefaults.FixedIssuer`, `ExternalIdentity.IsFixedIdentity`) and
  scheme (`ProxyIdentityDefaults.FixedScheme`), is refused together with `Enabled: true`, logs a warning at startup, and
  the `proxyIdentity` session section reports it as `isFixedIdentity` without a logout URL or switch cookies.

## [0.2.20] - 2026-10-19

### Added
- **`UnpooledNpgsqlSession`** (`Elarion.Sql.PostgreSql`): `await UnpooledNpgsqlSession.OpenAsync(connectionString, ct)`
  opens one dedicated, unpooled connection over a private `NpgsqlDataSource` and disposes both together. Unlike
  `new NpgsqlConnection(connectionString)`, which registers a data source per distinct connection string in Npgsql's
  static pool manager for the life of the process (with `Pooling=false` too, and through
  `ClearPool(new NpgsqlConnection(cs))`), it never touches that registry, and disposing it ends the server session
  with its advisory locks and `LISTEN`s. Use it for session-scoped work and for anything against a per-test or
  otherwise short-lived database; see *One database per test, and Npgsql's pool registry* in the persistence docs.

### Fixed
- **The migration runner's connection-string path no longer leaks into Npgsql's pool registry.**
  `new PostgreSqlMigrationRunner(connectionString, …)` opened its dedicated session with
  `new NpgsqlConnection(cs with Pooling=false)`, which registered a data source per database for the life of the
  process, so a suite migrating one fresh database per test kept every one of them. It now opens the session through
  `UnpooledNpgsqlSession`; closing it still ends the server session and releases the advisory lock.

## [0.2.19] - 2026-10-19

### Fixed
- **Model-derived SQL caches no longer keep EF models alive.** The EF/PostgreSQL stores that build raw SQL from the EF
  model (actor snapshots, resource grants, blob content and staged uploads, role leases, device keys and pairing
  codes, idempotency claims, scheduler claims, settings, Web Push subscriptions and VAPID keys) cached it in static
  dictionaries keyed strongly by `IModel`, so every model a process ever built stayed reachable. An application that
  builds many models in one process — a test suite with one model per host — leaked each model with its whole
  service graph until it ran out of memory. The caches are now `ConditionalWeakTable`s: an entry lives exactly as long
  as its model, and the SQL is still built once per model.

### Security
- **.NET servicing packages moved to 10.0.13** (`Microsoft.AspNetCore.*`, `Microsoft.EntityFrameworkCore.*`,
  `Microsoft.Extensions.*`, `Microsoft.Data.Sqlite`), which carries the fixed `System.Security.Cryptography.Xml`/`Pkcs`
  (GHSA-r955-8q5j-3h83, GHSA-7hqp-7c5m-4vq6, GHSA-c399-9853-6jmj, GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7).
  `Elarion.Settings.DataProtection` consumers get the patched assemblies transitively.

## [0.2.18] - 2026-10-13

### Added
- **Validation messages reach the generated client.** The JSON-RPC schema export (and the MCP tool input schemas built
  by the same exporter) dropped a DataAnnotations attribute's `ErrorMessage`, so client-side pre-validation reported
  Zod's generic English text. An attribute with an explicit message — `ErrorMessage`, or a resource message through
  `ErrorMessageResourceType`/`ErrorMessageResourceName`, resolved at export time — now exports it under the vendor
  keyword `x-elarion-error-messages`, keyed by the constraint keyword it produced (`{"pattern": "…"}`), formatted
  exactly as the server's validator formats it (display name and bounds filled in). Default framework messages stay
  out. The TypeScript client generator passes each message to the matching Zod check
  (`.regex(new RegExp("…"), "…")`, `.max(20, "…")`, `z.enum([...], { message: "…" })`); schemas without messages
  generate byte-identically.
- **`RpcParamsValidationError.fieldErrors`.** A local params validation failure offered only Zod's error as `cause`,
  so a form that marks fields from a server validation error (`data.fieldErrors`) marked nothing. The generated error
  now exposes `fieldErrors: Record<string, string[]>`, built from the Zod issues in the server's key notation
  (`"address.street"`, `"lines[1].sku"`, `""` for the params object), so one form helper handles both. `cause` is
  unchanged.

## [0.2.17] - 2026-10-12

### Added
- **Proxy identity: the `proxyIdentity` session section names the signed-out switch value.** The section already
  named the development switch cookies whenever the stand-in is configured, but a client-side development menu still had
  to hard-code the reserved signed-out user value. It now carries `developmentSignedOutUser`
  (`ProxyIdentityDefaults.DevelopmentSignedOutUser`, `-`) exactly where `developmentUserCookie` is present, whoever is
  signed in or signed out, and omits it otherwise — so never for a real proxy deployment.

## [0.2.16] - 2026-10-11

### Added
- **Proxy identity: a signed-out value for the Development user switch.** The stand-in signed someone in on every
  request, so the application's signed-out behaviour could not be seen locally. The user switch value `-`
  (`ProxyIdentityDefaults.DevelopmentSignedOutUser`), in the `X-Elarion-Dev-User` header or the `elarion-dev-user`
  cookie, now makes the stand-in sign nobody in for that request — the same outcome as a proxy that forwarded no token:
  the request is anonymous, an endpoint requiring authorization is challenged with `401`, no `IExternalIdentityFeature`
  is captured, and the roles and groups switches are ignored. The `proxyIdentity` session section carries no identity
  but still names the development switch cookies, so a switcher can sign back in; removing the switch returns to the
  configured developer. The value is reserved: `AddElarionProxyIdentity` refuses a stand-in user (the configured
  developer or a `Development:Users` entry) whose subject or e-mail address is `-`. Validated proxy tokens never read
  the switch.

## [0.2.15] - 2026-10-11

### Fixed
- **Proxy identity: the `proxyIdentity` session section no longer reports `logoutUrl` for the Development stand-in.**
  The section carried the proxy's sign-out URL whenever `ProxyIdentityOptions.LogoutUrl` was configured, also when the
  identity was the stand-in, where there is no proxy session to end. `logoutUrl` is now present only for a real proxy
  identity; the development switch cookie names are unaffected.

## [0.2.14] - 2026-10-11

### Fixed
- **Proxy identity: the `proxyIdentity` session section survives an application replacing the principal.** The
  section read `ExternalIdentity` from `ICurrentUser`, which needs the token's `iss` and `sub`. An application that
  follows *Replacing the principal* — signing in a local account's principal after proxy authentication, or an
  anonymous one for a person it has no account for — therefore got no section: no address or name for its account
  menu, and no development switch cookie names for a person it treats as anonymous, which is exactly who a development
  user switcher must reach. The proxy scheme (`OnTokenValidated`) and the Development stand-in now capture the
  identity they accepted into `HttpContext.Features` as the new `IExternalIdentityFeature`, and the new
  `ExternalIdentity.TryRead(HttpContext, ProxyIdentityOptions)` reads it before falling back to `HttpContext.User`;
  ASP.NET Core's own authentication result cannot serve here, because assigning `HttpContext.User` clears it. The
  section reads the request (also from a JSON-RPC or MCP call; `AddElarionProxyIdentitySessionSection` now registers
  `IHttpContextAccessor`) and falls back to `ICurrentUser` without one. `developmentUserCookie`,
  `developmentRolesCookie` and `developmentGroupsCookie` are static configuration and now appear whenever the stand-in
  is configured (`Enabled: false`), independent of the identity; the section is omitted only when the proxy signed
  nobody in and the stand-in is not configured. The principal and `ICurrentUser` readers are unchanged.

## [0.2.13] - 2026-10-11

### Added
- **Proxy identity: roles and groups switches for the Development stand-in.** The stand-in could switch to any ad-hoc
  user by e-mail address, but that user had no roles or groups, so testing role-dependent behaviour (an owner or admin
  role the identity provider grants) needed a configured `Development:Users` entry per address.
  `ProxyDevelopmentIdentityOptions.RolesHeader`/`RolesCookie` (defaults `X-Elarion-Dev-Roles`/`elarion-dev-roles`)
  carry a comma-separated list that replaces the resolved user's roles for the request — the configured developer, a
  `Users` entry or an ad-hoc user alike; an empty header (or a cookie of `,`, since ASP.NET Core drops empty cookies)
  means no roles, and without the switch the configured roles stay. The roles are emitted under the configured
  `Claims:Roles` name, so `ICurrentUser.Roles`, `[RequireRole]` and `ExternalIdentity.Roles` see them.
  `GroupsHeader`/`GroupsCookie` (`X-Elarion-Dev-Groups`/`elarion-dev-groups`) do the same for groups. Like the user
  switch they exist only with `Enabled: false`, which is refused outside Development; validated proxy tokens never
  read them. The `proxyIdentity` session section adds `developmentRolesCookie` and `developmentGroupsCookie` beside
  `developmentUserCookie`, so a switcher UI can set all three.

### Documentation
- **Replacing the principal after proxy authentication.** The *Proxy identity* page gains a *Replacing the principal*
  section, and *Current user* a *One mapping per host* note: `ICurrentUser` reads every principal through one
  `ClaimsCurrentUserOptions` mapping, the first registered wins (`TryAdd`, so `AddElarionIdentity` after
  `AddElarionProxyIdentity` keeps the proxy's names), and an application that signs in its own principal — a local
  account's from ASP.NET Core Identity's claims-principal factory, or a hand-built one — builds it under that mapping's
  claim types instead of registering a second mapping. The recipe points `IdentityOptions.ClaimsIdentity` at the
  mapping resolved from DI; a test pins it.

## [0.2.12] - 2026-10-10

### Security
- **BREAKING: `/rpc` refuses a request whose `Content-Type` is not JSON.** `MapElarionJsonRpc` parsed and
  dispatched any POST body that was valid JSON, so a cross-site `<form enctype="text/plain">` whose field spelled
  out a JSON-RPC envelope (or a `no-cors` fetch with an untyped body) reached the handlers with the browser's
  cookies, without a CORS preflight. The endpoint now answers HTTP 415 with a JSON-RPC `invalid_request` envelope
  unless the content type is `application/json` or `application/*+json`, a missing header included, consistent with
  the `[HttpEndpoint]` binder; a JSON body makes every cross-origin call preflighted. The generated TypeScript client
  already sends the header. Migration: add `Content-Type: application/json` to hand-written callers (`curl -d`
  without `-H`); a host without cookie authentication whose callers cannot send it may set
  `JsonRpcOptions.RequireJsonContentType = false`. `MapElarionMcp` needs no change: the MCP transport already
  refuses a non-JSON body with 415 (now covered by a test).
- **`UseElarionCrossOriginProtection` refuses cross-site WebSocket handshakes.** The protection passes GETs, but a
  WebSocket handshake is a GET that the browser sends cross-site with its cookies and without CORS, and the opened
  socket can send and read anything (Cross-Site WebSocket Hijacking) — on `MapElarionConnectionSocket` endpoints,
  hand-written `UseWebSockets` routes and SignalR hubs alike. A GET whose `Upgrade` header names `websocket` is now
  judged like an unsafe request: `Sec-Fetch-Site`, then `Origin`, against the request's own origin and
  `AllowedOrigins`. Same-origin and allowed-origin handshakes, and clients that send no `Origin` (devices, servers),
  connect as before; other GETs are unaffected. The middleware reads the header itself, so it still belongs before
  `UseWebSockets` and routing.

### Added
- **`app.UseElarionCrossOriginProtection(o => …)`: CSRF defense for hosts whose browsers authenticate with a
  cookie.** Form and file `[HttpEndpoint]` routes, `MapElarionBlobUploads()` and hand-written routes accept
  cross-site "simple" requests, and ASP.NET Core only offers token-based antiforgery. The middleware (in
  `Elarion.AspNetCore`, placed before authentication) refuses every method except GET/HEAD/OPTIONS/TRACE, and every
  WebSocket handshake, when `Sec-Fetch-Site` is `same-site`/`cross-site` and the `Origin` is not in `AllowedOrigins`,
  or, for browsers without Fetch Metadata, when the `Origin` is neither the request's own origin nor allowed
  (`Origin: null` and duplicate `Origin` headers included). A request with neither header (server-side rendering,
  scripts, server-to-server) passes, `ExemptPathPrefixes` leave routes such as an OpenID Connect `form_post` callback
  alone, and allowed origins are validated at startup. A refusal is HTTP 403 with a ProblemDetails `code` of
  `cross_origin.refused` (`CrossOriginProtectionErrorCodes.Refused`), written without depending on the host's JSON
  configuration. The hosting page gains a *CSRF and cookie authentication* section listing what each surface is
  protected by.
- **`Elarion.AspNetCore.ProxyIdentity`: authentication for apps behind an authenticating reverse proxy (ADR-0084).**
  Apps behind Cloudflare Access, Google IAP, oauth2-proxy or an OIDC gateway otherwise each wire the same JwtBearer
  adapter by hand, and a hand-rolled key cache easily refuses concurrent first requests while its first fetch runs.
  `AddElarionProxyIdentity(
  configuration, environment)` binds the `ProxyIdentity` section and reads the token only from the configured header
  and/or cookie (a `Bearer ` prefix is stripped); it validates issuer, audience (required unless `AllowAnyAudience`),
  lifetime and signature with `MapInboundClaims = false`. Keys come from a JWKS URL or OpenID Connect discovery
  through IdentityModel's `ConfigurationManager` (single-flight first fetch, background refresh, current keys kept on
  a failed or refused refresh; a discovery document must name the configured issuer; the last-known-good grace is off
  by default). It refuses to start outside Development when disabled or incomplete, maps `ICurrentUser` to the
  configured subject/e-mail/`roles` claims, and in Development signs requests in as a stand-in identity switchable by
  the `X-Elarion-Dev-User` header or `elarion-dev-user` cookie. `ExternalIdentity.TryRead` (from a principal or
  `ICurrentUser`) returns issuer, subject, e-mail with an `EmailTrust` decision, name, groups and roles;
  `AddElarionProxyIdentitySessionSection()` adds a `proxyIdentity` section to the session snapshot. The new *Proxy
  identity* page has recipes for each proxy.
- **Errors: `[ProducesError]` on a decorator, an `[AppModule]` class or the assembly (ADR-0080 update).** A failure
  many handlers share no longer needs an attribute on each handler. `[assembly: ProducesError(ErrorKind.NotFound)]`
  declares the kind-default code for every operation in the assembly, the same attribute on a module class for every
  operation in the module, and on a pipeline decorator for every operation whose resolved `[DecoratorList]` includes
  it (a decorator excluded by its generic constraints adds nothing; one with an `AppliesTo` predicate adds its errors
  to every operation it can wrap). The declarations are merged into each operation's manifest entry, dispatcher
  registration, `rpc-schema.json` and generated TypeScript client, so the Development-only "does not declare" warning
  no longer fires for them. Per code, the declaration closest to the handler wins: the handler, the framework's
  implied errors, the decorators, the module, then the assembly. `ELERR001`/`ELERR002` messages now name the
  declaring type or assembly instead of always saying "Handler". The Billing sample declares `not_found` once for its
  application assembly; regenerate `rpc-schema.json` and the TypeScript client to pick up new declarations.
- **OpenAPI: the ProblemDetails schemas declare the error contract's `code` and `data` (ADR-0080).** Every Elarion
  failure over HTTP carries a stable `code` and, for a typed payload, `data`, but the document only described the
  standard RFC 7807 members, so a client generated from it (`@hey-api/openapi-ts`, `openapi-typescript`, Kiota) saw
  the code as an unknown extension and had to cast or parse `detail`. `AddElarionOpenApi()` now adds both as optional
  members of every `ProblemDetails`-derived schema; the generated `error.code` is a typed `string`.
- **TypeScript client: the TanStack Start adapter forwards configurable request headers during SSR.** The generated
  `start-adapter.ts` forwarded only the incoming `cookie`, so an app behind an authenticating reverse proxy (Cloudflare
  Access, Google IAP, oauth2-proxy) had to hand-copy the isomorphic read for the proxy's identity header — and keep the
  `createIsomorphicFn().server(...)` shape that import protection requires. `createStartRpcApi` now takes
  `forwardHeaders` (default `['cookie']`; the list replaces the default, `[]` forwards nothing), and the adapter
  exports `forwardRequestHeaders(names)` for composing into any other client. Names match case-insensitively, absent
  headers are skipped, explicit `headers` still win, and nothing is forwarded in the browser. `forwardRequestCookie`
  stays. Regenerate with `--framework tanstack-start` to pick it up.
- **`Elarion.EntityFrameworkCore.LeasedWork`: leased work rows for your own queue tables (ADR-0073).** The outbox's
  work-row lease is now a reusable EF Core primitive, so an outbound delivery, webhook, or retry table no longer
  rebuilds it from memory. An entity implements `ILeasedWorkRow` (`Id`, `LockId`, `LockedUntilUtc`) and maps it with
  `HasElarionLeasedWork(claimIndex, pendingFilter)`, which adds the lease columns and a required partial claim index.
  `ClaimPendingAsync(new LeasedWorkClaim<T> { … })` selects candidates, stamps a lease with one conditional update,
  and returns only the rows this worker won. The claim takes the consumer's eligibility filter, queue order, and
  optional `OnClaim` setters, such as counting the attempt at claim time. `FinalizeClaimAsync`, `ReleaseClaimAsync`,
  and `RenewClaimAsync` update a row only while the caller's token is still on it, and return `false` once another
  worker has reclaimed it. `LeasedWorkBackoff.Exponential`/`Ladder` compute the retry delay, and `Ladder` honors a
  longer remote `Retry-After`. No call holds a row lock or a transaction across the work itself. The outbox now
  claims and finalizes through the primitive. Its delivery behavior, retry formula, and table model are unchanged.
  The coordination capability page shows a delivery worker built on the primitive.

### Fixed
- **HTTP binding-tier failures carry `code: "validation"`.** A generated `[HttpEndpoint]` answered an unparseable or
  missing route/query/header/form value, or an empty or malformed JSON body, with a `ValidationProblem` that had no
  `code`, unlike the handler-tier validation failure it mirrors, so a client branching on `code` missed it.

### Documentation
- **TypeScript client: handlers exposed only over REST.** The client page now explains why a handler with
  `[HttpEndpoint]` but no `[Handler]` has no generated function (`rpc-schema.json` lists the JSON-RPC operations, and
  REST clients come from the OpenAPI document by design, ADR-0026) and gives the two supported paths: add `[Handler]`
  to get the generated function and typed error union, or generate from OpenAPI. The OpenAPI page gains a *Typed
  errors* section that branches on `error.code` instead of hand-parsing ProblemDetails.

## [0.2.11] - 2026-10-08

### Added
- **`@swimmesberger/elarion-pwa`: the installable-app shell (ADR-0083).** Install prompt, deploy updates, and an
  offline-capable service worker were hand-written in every app, with the same helpers copied byte for byte and a
  different bug in each copy. The new npm package ships them with the safety rules built in:
  `createInstallPrompt()` captures `beforeinstallprompt` and reports `'prompt' | 'ios' | 'none'` (iPadOS included);
  `createUpdateWatcher({ currentVersion })` checks for a new build on foreground return and reloads into it only on
  the next navigation that changed the path, with no dialog open or field focused and at most once a minute — never
  on the return itself, which wiped a form after the camera; `registerServiceWorker()` registers with
  `updateViaCache: 'none'`. The `/sw` entry's `registerShellRouter(self, …)` serves navigations network-only (with an
  offline page) or network-first (an SPA shell), hashed assets cache-first under a whole-build cap, and icons
  stale-while-revalidate; it never touches server prefixes (matched by path segment), non-GET, cross-origin or
  `no-store` requests, and never stores a redirected, opaque, partial, `no-store`, or (outside the shell) HTML answer.
  It composes with `registerWebPushHandlers(self)` in the same worker. The `/vite` entry's `appVersionFile()` publishes
  `/app-version.json` and bakes the same version into the bundle. The new *Installable apps (PWA)* page also covers
  bundling the worker, caching headers for ASP.NET Core and Caddy, and the iOS details.
- **Authorization: `[DeclarePermission(resource, verb)]` adds a permission to the generated catalog without requiring
  it.** A permission that a row-level rule checks on top of a coarser `[RequirePermission]` ("author or manager may
  delete") could only enter `ElarionPermissions`/`IPermissionCatalog` through a handler attribute, and a second
  `[RequirePermission]` on the handler ANDs and locks the author out — so role policy derived from the catalog never
  granted it. Place the attribute on the type that reads the permission; it joins that module's catalog (also
  cross-assembly through the manifest) and has no runtime effect.
- **Settings: `OptionsBuilder<T>.BindSecretSetting(definition, apply)` puts a secret setting on options without
  `IConfiguration`.** Secrets are never projected, so an adapter whose options bind from configuration (an SMTP
  password under `Email:Smtp`) could not mark its secret `Secret = true`. The extension (in
  `Elarion.Settings.Configuration`) applies the stored value from the resolution the projection refresher already
  performs, keeps only the bound definitions in memory and reloads `IOptionsMonitor`/`IOptionsSnapshot` on change; the
  rest of the section stays bound from configuration. A non-secret definition is rejected.

### Fixed
- **A `[RequirePermission]`/`[RequireRole]` on a `record` is no longer silently dropped from the permission catalog.**
  The catalog and manifest generators matched only `ClassDeclarationSyntax`, so the attribute on a record (a
  client-event contract, a rule type) built green and contributed nothing. Records are matched too.
- **A nullable enum request member is optional in the exported schema (ADR-0082).** Under a string-enum
  converter `Nullable<TEnum>` is exported as a bare value list with no `type` keyword (`{"enum":["A","B",null]}`), and
  the requiredness rule only looked for `null` in `type`/`anyOf`, so `Medium? Medium` landed in `required` although the
  runtime binds an omitted value as `null`. The generated TypeScript then demanded the key (`medium: … | null |
  undefined` instead of `medium?:`). Null membership is now also read from `enum`, for params, results and MCP input
  schemas alike. Regenerate `rpc-schema.json` and the TypeScript client to pick it up.
- **Settings: a declared default no longer masks deployment configuration in the `IConfiguration` projection.** The
  projection is registered after the host's other sources, so projecting a scalar default nobody set hid the
  appsettings/environment value at the same key for every non-pinnable definition (an app binding `SmtpOptions` from
  `Email:Smtp` had to drop its defaults to keep the appsettings values visible). The refresher and
  `SettingsConfigurationSnapshot.LoadAsync` now leave a default out when the deployment configuration (every provider
  except the projection) supplies a non-blank value there; a stored value is still projected and wins.
  `SettingsConfigurationProjection.Project` takes the configuration as a new optional `deploymentConfiguration`
  argument (without it every scalar default is projected, as before).

### Documentation
- **Settings: upgrading a store written before 0.2.8.** Raw-text rows written before definitions existed read as
  `Unreadable` from 0.2.8 on, and nothing normalizes them automatically. The settings concept page now says so and
  shows the supported one-time conversion: an `ICodeMigration` step that runs `ISettingNormalizer.NormalizeAsync` once
  per database, or the same call between the migration and `app.RunAsync()` for hosts that migrate otherwise.

## [0.2.10] - 2026-10-04

### Added
- **Web Push: `IVapidKeyStore.ImportAsync(keys, overwrite: false)`** imports an existing VAPID key pair into the
  store under the store's own protection, so an application migrating a pair from elsewhere no longer has to
  duplicate the private protection purpose format. It returns `VapidKeyImportResult` (`Imported`, `Unchanged` for the
  identical pair, `Replaced`, `Refused` for a different pair without `overwrite`), validates that the halves match,
  and is race-safe across nodes (primary-key insert, one winner). **BREAKING for a custom `IVapidKeyStore`:**
  implement the new member.

### Changed
- **BREAKING: `ISettingNormalizer` converts every definition type and reports per key.** `NormalizeAsync(scope,
  options?, ct)` now takes `SettingNormalizationOptions` (`KeyPrefix`, `RemoveUnrecoverable`) instead of a key
  prefix, and coerces legacy raw text for `bool`, integer/decimal/floating types, enums and string-serialized
  scalars (not only `string`), keeping text that already is valid JSON and never guessing records or collections.
  `SettingNormalizationReport` carries one `SettingNormalizationEntry` per key (`Rewritten`, `AlreadyCanonical`,
  `Unreadable` + reason without the value, `Removed`, `Skipped`) with computed counts; the old `Normalized` and
  `UnreadableKeys` members are replaced by `Rewritten` and `Where(SettingNormalizationOutcome.Unreadable)`. A secret
  row keeps its protection state (protected rows stay on their scheme, plaintext rows stay plaintext for the
  re-protector) and a row whose protection cannot be undone is never removed. `SettingDefinition` gains the abstract
  `TryCanonicalizeJson` (generated definitions are unaffected). Migration: pass
  `new SettingNormalizationOptions { KeyPrefix = prefix }`; read `report.Rewritten`/`report.Entries`.
- **BREAKING: the settings implementation classes are internal.** `SettingPins`, `SettingNormalizer`,
  `SettingResolver`, `SettingReprotector`, `SettingDefinitionCatalog` and `SettingsManager` were public concrete
  classes with generic names that collided with application types (an application's own `SettingPins` could not be
  imported next to `Elarion.Settings`). They are registered by `AddElarionSettings()` and used through their
  interfaces (`ISettingPins`, `ISettingNormalizer`, `ISettingResolver`, `ISettingReprotector`,
  `ISettingDefinitionCatalog`, `ISettingsManager`), which stay public. Migration: depend on the interface; to
  decorate or replace an implementation, register your own implementation of the interface before
  `AddElarionSettings()` (the registrations use `TryAdd`).

## [0.2.9] - 2026-10-04

### Added
- **Settings: pre-host snapshot, `GetResolvedAsync`, singleton pin check, legacy-row normalizer.**
  `SettingsConfigurationSnapshot.LoadAsync` runs the resolver and projection against a store before the host exists
  (and `AddElarionSettingsConfiguration(snapshot)` / `AddElarionSettingsSnapshot` seed configuration with it), with
  `SettingsConfigurationProjection.Flatten` public, so apps no longer copy the decode and flatten logic.
  `ISettingsManager.GetResolvedAsync<T>` returns `SettingValue<T>` (value, `SettingSource`, `Version`, `IsPinned`) to
  tell unset from defaulted. `ISettingPins` (singleton) answers `IsPinned`/`GetPinnedText` without a scope.
  `ISettingNormalizer.NormalizeAsync` converts legacy raw-string rows of `string` definitions to canonical JSON once,
  idempotently; reads deliberately do not guess (`42` is a valid string and a valid number), other types are reported.

- **Web Push: `IPushSubscriptionStore.ListSubscribedUserIdsAsync(among?)`** answers "which users own subscriptions"
  (distinct, ordinal-sorted; optionally narrowed to a candidate list) for the in-memory and EF stores, so an
  application can fan out to an audience without querying the store's table. **BREAKING for a custom
  `IPushSubscriptionStore`:** implement the new member.

- **Web Push: the VAPID private key is protected at rest.** `EfCoreVapidKeyStore` writes the private key through
  the registered `ISettingValueProtector` (ADR-0078's seam; `AddElarionSettingsDataProtection()` is the shipped
  implementation), bound to the public key, with the scheme in a new nullable `protection` column on
  `elarion_vapid_keys`. It fails closed: no protector means the store cannot be resolved, and an undecryptable
  payload throws instead of generating a replacement pair. Legacy plaintext rows (and payloads under a retired key)
  are re-protected in place on read. **BREAKING:** `Elarion.WebPush.EntityFrameworkCore` now references
  `Elarion.Settings`; a host must register an `ISettingValueProtector` (or its own `IVapidKeyStore`, or configure
  `WebPushOptions.PublicKey`/`PrivateKey`); add an EF migration for the `protection` column and the widened
  `private_key` (1024).

### Fixed
- **`@swimmesberger/elarion-webpush`: the registration lookup no longer hangs.** The helpers waited on
  `navigator.serviceWorker.ready`, which never settles when no worker controls the page (a Vite dev server, a page
  outside the worker's scope). They now use the page's active registration or the `registration` option, and
  otherwise wait at most `registrationTimeoutMs` (default 10 s) before throwing a `WebPushRegistrationError` that
  says how to fix it. `enablePush` keeps requesting permission before its first `await` (now pinned by a test that
  also covers the failing lookup) so Safari honours the prompt.
- **Settings projection no longer loses every stored setting because of one bad row.** Bulk resolution now flags a
  stored value that is not valid for its definition's type as unreadable (`ResolvedSetting.IsUnreadable`,
  `UnreadableReason`, also on `SettingDescription`) exactly like an undecryptable secret, and the configuration
  projection skips only that row; the refresher logs its key and reason once. Previously a single malformed row made
  the refresh throw and nothing reached `IConfiguration`.

- **Schema and runtime now agree on requiredness for nullable constructor parameters (ADR-0082).** A request type
  such as `record Search(string Query, string? Note)` was exported with `note` optional, but the canonical
  serializer (`RespectRequiredConstructorParameters`) rejected a request that omitted it with `-32602`. A type-info
  modifier on the canonical resolver chain (source-generated and reflection resolvers alike, also copied to the HTTP
  JSON options) now makes every nullable member optional to send and bound as `null`, so apps need no `= null`
  everywhere; non-nullable members without a default stay required. A nullable `required`/`[JsonRequired]` member is
  likewise optional on the wire.

- **A caller who may not call an operation now gets 401/403, not an invalid-params error, for a malformed payload.**
  JSON-RPC, MCP tool calls and the generated HTTP endpoints deserialized and rejected the payload (`-32602`/400)
  before authorization ran, which leaked parameter requirements to unauthenticated callers and inverted the usual
  401-before-400 order. When binding fails, the transport now asks the handler's new `IHandlerGate` (registered by
  the generator for every handler with an authorization decorator; reached through `HandlerRoute.EvaluateGateAsync`,
  `HandlerGates.EvaluateAsync` and `ElarionHttpEndpointBinder.TryAdmitAsync`) and answers with the authentication or
  authorization error (`-32005`/401, `-32003`/403). The gate covers the payload-independent requirements
  (authentication, permissions, roles, claims); policies, global rules and resource requirements stay in the
  decorator because they need the request. It is deliberately not an early exit, so when the payload binds the full
  pipeline still runs and denials stay audited and traced.

- **EF migration steps run each migration command on its own, like `Database.MigrateAsync()` (ADR-0081).** The step
  executed `IMigrator.GenerateScript(...)` as one batch, and that script does not terminate statements, so raw
  `migrationBuilder.Sql("...")` operations without a trailing `;` ran into the next one (syntax error) although the
  same migrations apply under `MigrateAsync()`. The step now generates the migration's commands with
  `IMigrationsSqlGenerator` and executes them one by one on the plan's connection and transaction, then writes EF's
  history row. A migration with a `suppressTransaction: true` raw SQL operation makes its step non-transactional.

### Changed
- **`FeatureEvaluationContext.Services` is optional.** It was `required`, forcing `Services = null!` in tests and in
  resolvers that need no services. A hand-built context now carries an empty provider (`GetService` yields `null`,
  `GetRequiredService` throws a message that names the cause); setting it to `null` throws, so it is never `null`.
  The ambient path (`FromScope`, `IFeatureFlagService.CreateContext()`) is unchanged and always carries the scope.
  Source-compatible: existing initializers keep compiling.
- **BREAKING: `MapElarionWebPush()` dispatches to application handlers instead of bypassing the handler pipeline.**
  The endpoints called `WebPushSubscriptionService` directly, so global authorization rules, realm/tenant rules,
  audit and rate-limiting decorators did not apply to subscribe/unsubscribe. They are now HTTP bindings for three
  handlers the application declares — `IHandler<PushSubscriptionRequest>`, `IHandler<WebPushUnsubscribeRequest>`,
  `IHandler<WebPushPublicKeyRequest, Result<WebPushPublicKeyResponse>>` (thin handlers delegating to
  `WebPushSubscriptionService`, shown on the capability page); a malformed body is answered by the handler's
  admission gate (401/403) before 400, and `MapElarionWebPush` throws at startup naming a missing handler. The
  wire shapes are unchanged; `WebPushUnsubscribeRequest` and `WebPushPublicKeyResponse` are now public types in
  `Elarion.WebPush`, and `PushSubscriptionRequest` gains a non-wire `UserAgent` that the endpoint fills from the
  header. Migration: declare the three handlers before calling `MapElarionWebPush()`.
- **BREAKING: `IAuthorizer` gains `AuthorizeGateAsync(requirements, ct)`**, the payload-independent half of
  `AuthorizeAsync` (anonymous opt-out, authentication, permissions, roles, claims). A custom or decorating
  authorizer must implement it; a decorator forwards to its inner `ClaimsAuthorizer`.
- **BREAKING: settings API tidy-up.** `SettingsConfigurationProjection.Project` returns `SettingsProjection`
  (`.Data` is the old dictionary, `.Problems` the skipped rows); `ISettingResolver.IsPinned` and
  `GetConfigurationChangeToken` moved to `ISettingPins`; the `SettingResolver` constructor takes
  `ISettingPins` and `IElarionJsonSerialization` instead of options and configuration; `SettingDefinition` gains the
  abstract `TryValidateJson` (generated definitions are unaffected). Structured (record/collection) **defaults** are
  no longer projected into `IConfiguration` — they were noise keys such as `self.runtime:applyStage`; stored values
  and scalar defaults still are. Migration: use `.Data` and `ISettingPins`; bind options with their own defaults.

## [0.2.8] - 2026-10-04

### Added
- **`Elarion.Settings.DataProtection`: secret settings protected at rest.** Definitions marked `Secret = true` are
  encrypted through `ISettingValueProtector` (the scheme is stored as entry metadata, the payload is bound to
  scope, owner and key), never returned by `DescribeAsync` and never projected into `IConfiguration`. A secret
  definition without a registered protector fails startup (no unprotected fallback).
  `AddElarionSettingsDataProtection` registers the Data Protection implementation and an optional startup
  re-protection; `ISettingReprotector` converges legacy plaintext and rotated keys idempotently.

### Changed
- **One migration plan: SQL scripts, C# code steps and EF Core migrations share a version sequence, history and
  lock (ADR-0081, breaking).** `Elarion.Migrations` now merges the steps of every *source* — embedded
  `V…__`/`R__` scripts, `ICodeMigration` classes, and EF Core migrations (new
  `Elarion.Migrations.EntityFrameworkCore`) — into one version-ordered sequence under one exclusive lock, so an
  expand migration, a C# backfill and a contract migration run in that order, once per database. Code steps
  run in the plan's transaction on the plan's connection by default (failure rolls back, records nothing, stops
  the plan, retries next start; `UseTransaction => false` is the explicit opt-out for long idempotent batches;
  `IsAlreadySatisfiedAsync` and `BaselineAsync` cover fresh and adopted databases). The history table is now
  step-shaped — `installed_rank, kind, version, description, step_name, checksum, outcome, …` — and a table
  written by the script-only runner is upgraded in place by the first run (rows keep their meaning, nothing
  re-runs). Migration: rename `MigrationScriptInfo` to `MigrationStepInfo` (`ScriptName` → `Name`;
  `MigrateAsync` returns `MigrationStepResult` with `.Step`/`.Outcome`/`.Duration`);
  `MigrationValidationError`/`MigrationExecutionException`/`MigrationFailedStateException` `.ScriptName` →
  `.StepName`; SQL that read `script_name`/`state` now reads `step_name`/`outcome`; a custom provider
  implements the narrowed `IMigrationSession` (`Connection`, history operations, `ExecuteSqlAsync(sql,
  transaction?)` — the runner owns the transaction). "At least one script source" is now "at least one step
  source", checked when the runner is built, and the `AddElarionMigrations` callback is optional. The migrations
  page moved from `capabilities/sql-migrations` to `capabilities/migrations`. **EF hosts:** replace
  `Database.MigrateAsync()` with `AddElarionPostgreSql(cs)` + `AddElarionMigrations(o =>
  o.AddEntityFrameworkMigrations<AppDbContext>())`; a database EF already migrated needs no baseline (its EF
  steps are recorded as `satisfied`). Operations EF marks `suppressTransaction` move to a
  `-- elarion: no-transaction` SQL script.
- **BREAKING: settings are declared definitions resolved through one layered resolver (ADR-0078).** Settings are
  declared once with `[Setting("key")]` on a `static partial` `SettingDefinition<T>` property of a
  `[SettingDefinitions]` class (key, type, default, scopes, `Secret`, `Pinnable`, description); a generator
  implements them and `ElarionSettingDefinitions.All` aggregates them across assemblies, seeded with
  `AddElarionSettings(o => o.AddDefinitions(ElarionSettingDefinitions.All))`. `ISettingsManager` is now
  definition-based: `GetAsync(definition)`, `SetAsync(definition, value)` returning `Result<SettingWrite>`,
  `ResetAsync`, `DescribeAsync`, `Watch(definition)`; the string-key `GetAsync(key, fallback)`, `GetStringAsync`,
  `SetStringAsync`, `RemoveAsync` and `SettingWriteResult` on the manager are gone. Reads layer default < store <
  configuration (configuration only for `Pinnable` global definitions; an empty value does not pin unless
  `EmptyConfigurationValuesPin`), and a write to a pinned definition is refused with an `AppError` coded
  `settings.pinned` / `settings.concurrency_conflict` (`SettingErrorCodes`) carrying a `SettingWriteFailure`. Undeclared or unregistered definitions and disallowed scopes throw.
  Migration: declare each key you used, replace string calls with the definition, handle the `Result`.
- **BREAKING: `ISettingsStore` carries protection metadata.** `GetAsync` returns `SettingEntry?`, `SetAsync` takes
  a `protection` argument, and `SettingEntry` gains `Protection`. The EF `Setting` row gains a nullable
  `protection` column (max 64): add it with an EF migration (`ALTER TABLE elarion_settings ADD COLUMN protection
  varchar(64) NULL`).
- **BREAKING: the settings `IConfiguration` provider is a projection of the resolver.**
  `AddElarionSettingsConfiguration` projects the effective global values (object values flattened to
  `key:property`), never secrets, and is skipped by the resolver so it cannot pin. `SettingsConfigurationProvider.Apply`
  takes a key/value dictionary and reloads only on change; `SettingsConfigurationRefresher` also takes
  `IConfiguration`. Register it after your other configuration sources.
- **Every feature flag is declared once and has exactly one owner (ADR-0079).** A flag is declared with
  `[FeatureFlag]` on an `IFeatureFlagResolver` class (code-defined) or `[BackendFeatureFlag]` (evaluated by the
  host's backend), with a description and `ExposeToClient`. Source generators build a catalog into the manifest,
  register each module's flags with the module, emit an `ElarionFeatureFlags` registry (`[assembly:
  GenerateFeatureFlags]`, in `[UseElarion]`) of typed `FeatureFlagKey`s, and report a flag used by
  `[FeatureGate]`/`[FeatureVariant]` but undeclared (`ELFLAG001`), declared twice incl. across assemblies
  (`ELFLAG002`), without an owner (`ELFLAG003`), outside a module (`ELFLAG004`), or blank (`ELFLAG005`).
  Evaluation takes an explicit `FeatureEvaluationContext` (user, roles, tenant, attributes, services); gates, the
  session snapshot and application code share one `IFeatureFlagService`/`IFeatureFlagCatalog`. An unknown name is
  disabled and logged once. **Breaking:** `[ClientFeatures]` and `ClientModuleManifest.Features` are removed
  (use `ExposeToClient = true` on the declaration); `IFeatureVariantService` is removed (`IFeatureFlagService`
  now has `GetVariantAsync`, context overloads and `CreateContext`); `OpenFeatureFeatureFlagService` and
  `OpenFeatureFeatureVariantService` are replaced by `OpenFeatureFlagEvaluator` (`IBackendFeatureFlagEvaluator`),
  and `ElarionEvaluationContext.Create` takes a `FeatureEvaluationContext`. Migration: declare every flag you
  gate on, expose, or select variants by; a host with backend flags still registers
  `AddElarionFeatureManagement`/`AddElarionOpenFeature` and now fails at startup without one.
- **BREAKING: errors are a declared contract with a stable code (ADR-0080).** `AppError.Code` is always present — each
  `ErrorKind` has a default code (`not_found`, `conflict`, `validation`, `business_rule`, `forbidden`,
  `unauthorized`, `internal`) and any factory takes a specific one; every factory (all kinds) now takes
  `(message, string? code = null, object? data = null)` and `AppError.Create(kind, ...)` is the general factory.
  Handlers declare their failures with `[ProducesError]`; the generator publishes them (plus the implied
  validation/authorization/feature-gate/idempotency errors) in the manifest and `HandlerDispatcher.Map(..., errors:)`,
  the schema export lists them per method under `errors`, and development logs an undeclared code once
  (`IErrorContractMonitor`, registered by `AddElarion`). One wire shape everywhere: JSON-RPC
  `error.data = { code, data? }` on every error (protocol errors included; `RpcError.Data` and `RpcErrorResponse.Data`
  are now the required `RpcErrorData`), HTTP ProblemDetails `code` + `data`, gRPC `elarion-error-code` trailer, MCP
  structured content `{ code, data? }`. The generated TypeScript `RpcError` is `RpcError<TCode, TData>`: `code` is now
  the stable string, the numeric JSON-RPC code moved to `rpcCode`, `data` is the typed payload; new `RpcMethodError<M>`
  unions, `isRpcMethodError`, and generated `rpcErrorDataSchemas`. The manifest schema version is now `2`: rebuild
  referenced module assemblies. *Migration:* change `AppError.X("m", data)` calls to `AppError.X("m", data: data)`,
  read `error.code`/`error.rpcCode` in TypeScript, regenerate the client, and add `[ProducesError]` to handlers that
  return specific codes.
- **BREAKING: requiredness comes from nullability, in both directions (ADR-0082).** A non-nullable property is
  `required` in `rpc-schema.json` (and the MCP input schemas); a nullable one is optional; a request property with a
  constructor default or a non-default initializer is optional to send. C# `required`/`[JsonRequired]` no longer change
  the schema, so `required string? X` is now optional. The canonical serializer enforces the contract
  (`RespectNullableAnnotations`, `RespectRequiredConstructorParameters`), and result/event types must not use
  `[JsonIgnore(Condition = WhenWritingDefault/WhenWritingNull)]` on non-nullable members: new error `ELRPC004`, and the
  exporter fails for event payloads. *Migration:* make optional response members nullable, give optional request members
  a constructor default, and regenerate `rpc-schema.json` and the TypeScript client.
- **The EF Web Push subscription store joins the caller's unit of work.** `EfCorePushSubscriptionStore` is now
  scoped over the caller's `TDbContext` instead of a singleton that opened its own scope and connection per
  operation. A subscribe, unsubscribe, or dead-subscription cleanup inside a command now commits or rolls back
  with it — and on SQLite no longer waits for the command's write lock until `database is locked`. The sender
  removes dead subscriptions after the parallel fan-out, sequentially, since a context allows one operation at a
  time. `AddElarionWebPushEntityFrameworkCore` also resolves the VAPID key pair at host start (a hosted service),
  so its first-use insert never runs inside a request. A singleton that injected `IPushSubscriptionStore` must
  resolve it from a scope now.
- **Web Push logs why a push service refused a message.** The delivery warning for a refusal now carries the
  service's reason from the response body (Apple's `{"reason":"BadDeviceToken"}`, FCM's sentence) instead of
  only the status code — capped at 256 characters and flattened to one line.

### Fixed
- **Web Push EF stores honor value converters and run on SQLite.** The subscription upsert and the VAPID key
  insert are raw statements, and their parameters were plain CLR values — so a model-wide value converter was
  skipped (a context storing `DateTimeOffset` as an integer got text in those columns, which it could not read
  back), and a null could not be typed. The parameters are now created from each column's own type mapping.
  The same statements run on SQLite (3.24+), which the store tests now exercise alongside PostgreSQL.
- **Web Push reaches Apple devices with a tag.** `WebPushMessage.Tag` was also sent as the RFC 8030 `Topic`
  header, and Apple's push service (`web.push.apple.com`) rejects every request that carries one with
  `400 BadWebPushTopic` — so every tagged message to Safari or an iOS home-screen app counted as `Failed` and
  never arrived. The header is no longer sent; the tag still travels in the payload and replaces a displayed
  notification on the device. A device that was offline may now receive each queued message instead of only
  the latest, each replacing the last as it is shown.

### Added
- **`ICodeMigration` and `Elarion.Migrations.EntityFrameworkCore` (ADR-0081).** `ICodeMigration` is a C# step
  with a `Version` in the same space as SQL scripts, registered at compile time through
  `[GenerateContractSetRegistration(typeof(ICodeMigration))]` or `AddCodeMigration<T>()`, resolving its services
  from a fresh scope per step (`MigrationStepContext`). `IMigrationStepSource` is the extension point for further
  step kinds; `AddEntityFrameworkMigrations<TContext>()` contributes every EF migration of a context as one step
  each, executing the migration's own generated SQL in the plan's transaction. See the new
  [migrations](docs/capabilities/migrations.mdx) page.
- **SQL array parameters (ADR-0077).** `SqlArray.Of(collection)` binds a collection as **one** array-valued
  parameter instead of the `IN`-list expansion a collection hole gets: `WHERE id = ANY({SqlArray.Of(ids)})`
  renders `= ANY(@p0)` with a typed `T[]` value — one parameter and one cached plan whatever the length, and an
  empty array keeps both `= ANY` and `<> ALL` correct. PostgreSQL binds it as the matching array type
  (`AddElarionPostgreSql` now enables the slim builder's array mappings); every other provider fails with
  `NotSupportedException` when the statement is bound, before anything executes, naming the `IN {collection}`
  alternative. The wrapper is a value type and statements without arrays allocate exactly as before
  (`SqlStatementBuildingBenchmarks.ArrayParameter`).
- **`ELSQL012` analyzer warning.** A collection interpolated where the SQL expects an array value — inside
  `ANY(`/`ALL(`/`SOME(` or next to `@>`, `<@`, `&&` — is reported at build time instead of failing in the
  database at run time; the message names both `IN {collection}` and `SqlArray.Of(…)`. Under
  `TreatWarningsAsErrors` this fails the build for existing statements with that mistake.

## [0.2.7] - 2026-09-25

### Changed
- **Generator-owned HTTP endpoint binding (ADR-0071, breaking).** `[HttpEndpoint]` registrations no longer
  emit typed minimal-API lambdas that relied on ASP.NET Core's Request Delegate Generator for AOT safety —
  a premise that could never hold, because RDG is itself a source generator and cannot see another
  generator's output, so every generated endpoint silently fell back to the reflection-based
  `RequestDelegateFactory` (broken under Native AOT; the compile-time IL2026/IL3050 signal was suppressed
  by RDG's own diagnostic suppressor). The generator now classifies every request member at compile time
  (route token, query, header, form, file, or one `[FromBody]` member; `string`/enum/`IParsable<T>`
  parsing, requiredness from `required`/nullability/defaults) and emits an AOT-safe
  `Map*(string, RequestDelegate)` registration that binds through the new
  `Elarion.AspNetCore.ElarionHttpEndpointBinder` — one reflection-free code path under JIT and AOT.
  Binding failures now use the canonical RFC 7807 `ValidationProblem` contract (400 with a field-keyed
  `errors` map; 415 for a non-JSON body); unbindable member types are the new compile-time `ELHTTP005`
  diagnostic. OpenAPI descriptions are preserved by attaching a metadata-only "API shape" method per
  endpoint (ApiExplorer needs a `MethodInfo`); the generator copies each bound member's constant-argument
  DataAnnotations attributes onto the shape parameters, so route/query/header/form constraints such as
  `[Range]` and `[StringLength]` keep flowing into the served document. The emitted binding is
  allocation-lean by design — by-`ref` struct error state, mapping-time `JsonTypeInfo` resolution — and
  benchmarked at parity-or-better with the RDG-compiled equivalent of the same endpoints
  (`tests/Elarion.Benchmarks`, `HttpEndpointDispatchBenchmarks`). Framework `Map*` extensions
  (session, client events, streams, connection sockets, blob and resumable uploads) moved to the same
  `RequestDelegate` shape.
  The EdgeTelemetry sample now exercises a generated `[HttpEndpoint]` under `PublishAot`. Migration:
  rebuild module assemblies against this version (the assembly manifest's HTTP entry moved to
  `Elarion.Manifest.HttpEndpoint.v2`); `ProducesElarionErrors` is now generic over
  `IEndpointConventionBuilder` (recompile; framework `Map*` extensions now return
  `IEndpointConventionBuilder` instead of `RouteHandlerBuilder`); hosts that relied on ASP.NET's
  automatic antiforgery requirement on form-binding endpoints must enforce antiforgery explicitly.
- **`[ResourceFilter<T>]`, `WhereAuthorized`, and `IQueryAuthorizer<T>.Matches` moved from `Elarion.Paging`
  to `Elarion.Abstractions.Authorization` (breaking).** None of them touch EF Core or pagination, and
  `IQueryAuthorizer<T>` — the interface the attribute's generator implements — was already in Abstractions, so an
  application that needed data-level authorization but did not paginate took the pagination package for one
  attribute. Migration: replace `using Elarion.Paging;` with `using Elarion.Abstractions.Authorization;` where
  these are used (keep both if the file also pages). A namespace is part of type identity, so no type-forward
  softens this; `Elarion.Paging` is now exactly what its description says it is.
- **`Elarion.EntityFrameworkCore` now depends on `Elarion.Abstractions`.** The tenancy contracts
  (`ITenantScoped<T>`, `ITenantContext`) live in Abstractions, which has no runtime-integration dependencies, so
  the reference adds nothing beyond the contracts themselves.
- **`Elarion.EntityFrameworkCore` now depends on `Microsoft.EntityFrameworkCore`.** The package was
  marker-and-generator only; the new opt-in value-shape conventions (`UseElarionEnumStringConversions`,
  `HasElarionJsonStringArray`, `ElarionValueComparers`) configure a real `ModelBuilder`, so EF Core is now a
  package dependency. The reference stays provider-neutral — nothing in the package touches a provider API —
  and every assembly that already declared `[EntityConfiguration]`/`[GenerateDbSets]` referenced EF Core
  anyway.

- **Attribute properties are `init`-only (breaking).** The remaining settable properties on framework attributes —
  `[RequireResource]`, `[ResourceFilter]`, `[ElarionAuthorizationDefaults]`, `[FeatureGate]`, `[FeatureVariant]`,
  `[ConfigurationVariant]`, `[UseElarionSql]`, and every `[GenerateElarion*]` table attribute — are now `init`,
  matching the rest of the attribute surface. Attribute usage (`[FeatureGate("x", Negate = true)]`) is unchanged;
  only code that assigned these properties on a constructed attribute instance must move the value into an
  object initializer.

- **Dependency refresh.** .NET 10 servicing packages to 10.0.12 (`Microsoft.Extensions.*` 10.10.0 where
  versioned separately), `Microsoft.OpenApi` 2.12.2 (the floor `Microsoft.AspNetCore.OpenApi` 10.0.12
  now requires), `ModelContextProtocol.AspNetCore` 2.2.0, gRPC 2.84.0, OpenTelemetry 1.19,
  `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3, OpenFeature 2.14.1, and current test tooling (xunit v3
  4.0.1 on MTP v2, Testcontainers 4.15.0). The generator Roslyn floor stays at 5.6.0 to match the
  `global.json` SDK band (10.0.3xx). The TypeScript packages build with TypeScript 6 and test with Vitest 5.

### Added
- **Web Push (ADR-0076, #162).** Notify users whose app is closed — the half of browser delivery that client
  events cannot cover. **`Elarion.WebPush`** ships `IWebPushSender` (`SendToUsersAsync`/`SendToCurrentUserAsync`
  with a `WebPushMessage` of title, body, url, tag, urgency, and TTL): RFC 8291 `aes128gcm` encryption and RFC
  8292 VAPID signing on the .NET crypto primitives (AOT-safe, no third-party push SDK, pinned to the RFC test
  vector), bounded-concurrency fan-out, and deletion of subscriptions the push service reports gone (404/410) or
  that are malformed, while transient failures keep them. VAPID keys resolve configuration → store → generate,
  race-safe across nodes. `WebPushSubscriptionService` binds subscriptions to `ICurrentUser` (upsert by
  endpoint, reassigning a device that re-subscribes under another account) for application `[Handler]`s, and
  endpoints are restricted to https on the known push services by default (a fail-closed SSRF guard,
  `AllowedEndpointHosts`/`AllowAnyEndpointHost` to widen it). **`Elarion.WebPush.EntityFrameworkCore`** adds the
  `elarion_push_subscriptions`/`elarion_vapid_keys` tables via `[GenerateElarionWebPush]` (new diagnostic
  `ELWP001`) or `modelBuilder.UseElarionWebPush()`; **`Elarion.WebPush.AspNetCore`** maps
  `MapElarionWebPush()`. The new npm package **`@swimmesberger/elarion-webpush`** provides
  `pushAvailability()` (including iOS "add to Home Screen first"), gesture-safe `enablePush`,
  `subscribe`/`unsubscribe`/`isSubscribed`/`refreshOnStart` over a pluggable server API, and a service-worker
  module (`/sw`) for `push`, `notificationclick`, and `pushsubscriptionchange`.
- **Ambient tenant scoping (ADR-0075).** Per-tenant isolation is now a property of the scope rather than
  something every query and every `Add` has to remember. An entity implements `ITenantScoped<TTenantId>`
  (`Guid`/`string`/`int`/`long`) and gets two legs from one marker: a **named EF Core query filter** attached by
  `ApplyElarionTenantScoping` (emitted by `[GenerateElarionTenantScoping]` into the existing per-feature
  model-configuration seam), and a **`SaveChanges` interceptor** that stamps the tenant on insert, verifies a
  hand-set one, and refuses an update or delete that reaches outside the current tenant or moves a row between
  tenants (`TenantScopeViolationException`). The filter compares against a *nullable* key, so an unresolved
  tenant matches no rows instead of falling back to `Guid.Empty`/`0`. Work that legitimately spans tenants
  declares it — `using var _ = tenant.SystemScope();` — so "every tenant" is greppable rather than being an
  absent call; `tenant.Scope(tenantId)` enters one explicitly, which is how asynchronous resolution and
  per-tenant workers opt in. The tenant comes from the `ITenantResolver` seam (`ClaimsTenantResolver` reads a
  configurable claim; two tenant claims resolve to nothing rather than the first), and the scoped
  `ITenantContext` reaches the model through the context's options, so registration is `AddElarionTenantScoping()`
  plus `AddElarionTenantScopingEntityFrameworkCore<TDbContext>()`. This is the repository's only global query
  filter, and the exception the [archive/restore recipe](docs/capabilities/archive-restore.mdx) already named.
  Requires `AddDbContext` (not `AddDbContextPool`, which would pin every scope to the first one's tenant);
  raw SQL, the AOT SQL tier, and bulk COPY bypass both legs, as they bypass `[ResourceFilter]` today.
- **Per-endpoint HTTP conventions: the `CustomizeEndpoint` hook (ADR-0072).** An `[HttpEndpoint]` handler
  may declare `public static void CustomizeEndpoint(IEndpointConventionBuilder)`; the generated
  registration captures the endpoint builder and calls the hook after the emitted metadata chain, so one
  endpoint can attach host conventions — an authorization policy, rate limiting, output caching, extra
  metadata — without leaving the generated path (previously the only options were the module-level group
  or hand-written `MapEndpoints` mapping). The contract is checked at compile time: a method named
  `CustomizeEndpoint` with any other shape warns with the new `ELHTTP006` diagnostic and is ignored.
  The hook rides the assembly manifest's HTTP entry as a count-gated appended field, so module assemblies
  built before this version decode unchanged. Declaring the hook opts the handler's assembly into an
  ASP.NET Core reference, the same deliberate trade as the `[From*]` binding opt-ins; business
  authorization stays in the handler pipeline (`[Require*]`), and the generator still never reads
  `[Authorize]`/`[AllowAnonymous]` off handlers.
- **`201 Created` responses: the `ElarionCreated<T>` envelope (ADR-0072).** Declaring
  `Result<ElarionCreated<T>>` as a handler's response marks the operation as a resource creation once, the
  same declare-once pattern as `ElarionFile`: the generated `[HttpEndpoint]` mapping translates a success
  through the new `ElarionHttpResults.ToCreatedResult` — `201 Created`, the envelope's optional
  `Location` as the response header, and the inner value as the JSON body — and the emitted OpenAPI
  response metadata advertises `201` with the inner type, because the envelope is peeled at compile time
  and never appears on the HTTP wire. Failures keep the central `AppError` → RFC 7807 translation
  unchanged. On the name-routed JSON surfaces the envelope serializes as a plain object
  (`value` + `location`); prefer a plain response type for operations designed for JSON-RPC/MCP.
- **Schema-scoped PostgreSQL migrations.** `AddElarionPostgreSql` gained an optional `schema` argument
  that puts the schema on the data source's `Search Path`, so prefix-free migration scripts and
  unqualified application queries resolve through one setting and cannot drift into different schemas.
  It is a registration argument next to `advisoryLockKey`, deliberately not a `MigrationOptions`
  property: the schema belongs to the connection (`Search Path=app` in the connection string is the
  same thing, and wins if both are given), and the `NpgsqlDataSource` overload therefore takes no
  `schema` argument at all. On top of the connection setting the migration runner adds the part a
  connection cannot do: it creates the schema if it is missing — on exclusive sessions, under the
  advisory lock it already holds, so concurrent starters cannot race `CREATE SCHEMA` into a unique
  violation — and writes the history table schema-qualified, so two schemas in one database keep
  independent histories and a script that leaves `search_path` pointing elsewhere cannot misplace
  history rows. Multi-schema deployments follow from one connection string per schema; give them
  distinct `advisoryLockKey` values to migrate concurrently. The database-neutral migration core is
  unchanged, and SQLite (which has no schemas) is unaffected.
- **Self-contained module JSON composition: the `AddJsonTypeInfoResolver` hook.** A module's generated
  `ConfigureDefaultServices` now contributes the module's own `GetJsonTypeInfoResolver()` through a new
  hook appended to the per-module skeleton, so registering a module brings its `System.Text.Json` metadata
  with it. Previously that contribution lived only in the host assembly's generated
  `ElarionBootstrapper.AddElarion`, so any composition that was not the full host — most commonly an
  application-layer test project, which cannot reference the API assembly's bootstrapper without inverting
  the dependency — got an `IElarionJsonSerialization` with an empty resolver chain, and typed settings,
  idempotency replay, and caching threw at first use. The host bootstrapper still contributes every enabled
  module's context (module assemblies built by older generators depend on it); the resulting double
  contribution is neutralized by composing the resolver chain idempotently — the same resolver *instance*
  lands in it once. `GetJsonTypeInfoResolver()` must therefore be pure and return a stable instance (a
  generated context's `.Default`, or a `static readonly` field): a body that mints one per call, typically
  `JsonTypeInfoResolver.Combine(…)`, is contributed twice. A type missing from every context now fails with
  a message naming the type and the remedy instead of the BCL's type-only text.
- **`ELID001`: prefer `Guid.CreateVersion7()` over `Guid.NewGuid()`.** A new **Warning**-severity analyzer
  ships in the `Elarion` package (category `Elarion.Identifiers`), flagging every reference to
  `Guid.NewGuid()` — called, or passed as a method group such as `AddSingleton<Func<Guid>>(Guid.NewGuid)`.
  A UUIDv7's time-ordered prefix keeps primary-key b-tree inserts append-mostly where random v4 ids scatter
  across the index, and the convention covers never-persisted identifiers too so the codebase reads one way
  (ADR-0038). Flagging every site is deliberate: whether a given id becomes a key is not decidable at the
  call site. **Upgrade impact:** a host building with `TreatWarningsAsErrors` will fail on existing
  `Guid.NewGuid()` calls. Switch them to `Guid.CreateVersion7()`, or — where the id must be *unpredictable*,
  since a v7 leaks its creation instant and carries only 74 random bits — keep v4 and suppress the rule at
  that site with a justification:
  `#pragma warning disable ELID001 // A share token must be unpredictable.`. There is deliberately no code
  fix: the replacement is a one-token edit named in the message, and a fix provider would need a
  `Microsoft.CodeAnalysis.Workspaces` reference RS1038 forbids in a compiler-loaded analyzer assembly.
- **Opt-in EF value-shape conventions.** `Elarion.EntityFrameworkCore` gained three conveniences every EF
  consumer otherwise hand-rolls. `ElarionValueComparers.Sequence<T>()`/`SequenceList<T>()` are the blessed
  comparers for a converted collection property — consistently order-dependent (`SequenceEqual` equality, an
  order-sensitive hash over the same elements, a shallow-copy snapshot that carries `null` through), because
  the subtle bug is a comparer whose equality and hashing halves disagree and make change detection depend
  on element order by accident. `PropertyBuilder<string[]>.HasElarionJsonStringArray()` configures a JSON
  text column **and** attaches that comparer in one call — the pairing is the API, since a converted
  collection with no comparer is compared by reference and misses every in-place edit. And
  `ModelBuilder.UseElarionEnumStringConversions(params Assembly[])` stores enums as their names rather than
  their ordinals, so a text column survives reordering or inserting enum members; pass the assemblies owning
  your entities (the argument-less call rewrites *every* entity in the model, including types a third-party
  package mapped into the same `DbContext`). Explicit configuration always wins, nullable enums are covered,
  and there is no options bag beyond the scope. The sortable-`DateTimeOffset`-on-SQLite case stays a
  documented recipe rather than an API: it is provider-specific and lossy.

- **Global authorization rules: the `IGlobalAuthorizationRule` seam.** A cross-cutting rule registered with
  `AddElarionGlobalAuthorizationRule<T>()` is evaluated for every authorized handler invocation — after the
  authenticated gate, before the handler's declared permission/role/claim/policy/resource checks — for the
  conditions that are not per-handler: a suspended tenant, a lapsed subscription, a maintenance lockdown.
  Rules are additive, run in registration order, and the first non-null `AppError` reaches the caller
  **unchanged**, so the rule chooses the outcome kind (a rule that must not disclose a resource answers
  `NotFound`; one that states the denial answers `Forbidden`). `[AllowAnonymous]` handlers still skip
  authorization entirely, rules included. A rule runs wherever the authorization decorator is attached, so
  pair it with `[assembly: ElarionAuthorizationDefaults]` for broad coverage — that reaches every handler
  except event-consumer handlers, which are exempt from implicit attachment. Client-event subscriptions are
  covered too (see Fixed).
- **A decoratable authorizer.** `AddElarionAuthorization()` now registers the concrete `ClaimsAuthorizer` as
  its own service and resolves `IAuthorizer` from it, so a host decorator can take `ClaimsAuthorizer` as its
  inner authorizer and both resolve to the same scoped instance. Every registration remains `TryAdd`, so a
  host registration placed **before** the framework call still wins outright. Note that only
  `ClaimsAuthorizer` evaluates global rules: wholesale replacement makes them inert, decoration keeps them
  running.
- **Application sections on the client-capability snapshot: `IClientSnapshotContributor`.** Register a
  contributor with `AddElarionClientSnapshotContributor<T>(sectionResolver)` and it adds one named section to
  the `elarion.session` snapshot — the seam for bootstrap data the framework does not own (tenant, branding,
  onboarding state) that a frontend would otherwise fetch with a second round trip. Contributors are scoped
  (so they may inject the current user or a `DbContext`), returning `null` omits the section entirely, and
  the optional resolver argument contributes the payload types' source-generated JSON context to the
  canonical serialization chain so the snapshot stays reflection-free under Native AOT. A host with no
  contributors serializes byte-identically to before (`sections` is omitted, not empty); two contributors
  declaring the same section name throw, because section names are wire keys. On the client,
  `ClientSnapshot` gains an optional `sections` and `SessionCapabilities` a `getSection<T>(name)`.
  Re-export `rpc-schema.json` and regenerate the client after adding a contributor — the generated result
  validators strip unknown keys, so a stale schema silently drops `sections`.
- **Reactive client capabilities (ADR-0074).** `@swimmesberger/elarion-contributions` gains a store layer
  above its pure resolution: `CapabilitySource` (a `CapabilityReader` that can announce changes),
  `createCapabilityStore`, and `createContributionRegistryStore`. A capability store *is* a
  `CapabilityReader`, so it goes into a TanStack router context once and `redirectUnless` re-reads it per
  navigation with no adapter change; a registry store rebuilds lazily through the unchanged pure
  `createContributionRegistry`, keeping `current` referentially stable for `useSyncExternalStore` and keeping
  a duplicate-id error at the read that surfaces it. `ContributionProvider` and `provideContributions` accept
  either a plain registry or a store. The TypeScript client generator emits a matching
  `createSessionCapabilitiesStore(fetchSnapshot)` — `current`/`refresh()`/`subscribe()`, fail-closed reads
  until the first refresh completes, and overlapping refreshes applied in call order so a slow earlier fetch
  cannot overwrite a newer snapshot. It satisfies `CapabilitySource` structurally, so neither package
  references the other. Existing call shapes are unchanged; stores are opt-in.

### Fixed
- **Packages now ship their XML documentation file, so doc comments reach consumers.**
  `GenerateDocumentationFile` was never set, so every published package contained only the assembly and
  consumers got no IntelliSense, hover text, or parameter help for any Elarion API — the surface an Elarion
  API is normally met through, since handlers, generators and analyzers mean it is discovered rather than
  browsed, and coding agents read exactly the metadata IntelliSense reads. It is enabled for everything under
  `src/` (tests, benchmarks and samples are unaffected), and the SDK packs `$(AssemblyName).xml` into
  `lib/$(TargetFramework)` on its own. Turning it on also surfaced documentation that had silently rotted:
  crefs to types that moved (`TcpConnectionHandler.ConfigureConnectionAsync`,
  `WebSocketConnectionHandler.ConfigureConnectionAsync`, `TcpOutboundWriter.WriteFrameAsync`,
  `IAuthorizationPolicy.Name` — none of which exist), crefs that never resolved across the
  Abstractions/core boundary, `paramref`/`typeparamref` tags naming parameters their type does not have, and
  undocumented public members on `JsonRpcIdInfo`, `SqlInterpolatedStringHandler`, the stream decorators and
  the HTTP body binder. All are fixed; the build stays warning-free with `TreatWarningsAsErrors`, with no
  blanket `NoWarn CS1591`.
- **Client-event subscriptions bypassed the authorizer for authenticated-only topics.**
  `ClientEventSubscriptionResolver` decided the "authenticated" requirement itself and consulted
  `IAuthorizer` only for topics declaring a permission, role, claim, policy, or resource requirement. Since
  every topic requires authentication and nothing more by default, the common case never reached the
  authorizer at all — which meant a registered `IGlobalAuthorizationRule` (a suspended tenant, a maintenance
  lockdown) gated request/reply but silently exempted the corresponding subscribe, letting a live stream
  outlive the gate. Any topic declaring a requirement is now decided by the `IAuthorizer` when one is
  registered. Hosts that never registered the authorization package are unaffected: with no `IAuthorizer`
  there is no rule set to bypass, so an authenticated-only topic still resolves, and anything beyond
  authentication still fails closed exactly as before.
- **Authorization denial telemetry reported the wrong outcome for non-forbidden denials.** Both the handler
  and stream authorization decorators collapsed every non-`Unauthorized` denial to
  `elarion.authorization.outcome="forbidden"`, so a global rule answering `NotFound` was counted as a
  403. The tag now follows the denial's `ErrorKind` (`unauthorized`, `forbidden`, `not_found`, …); `ErrorKind`
  is a closed enum mapped to constants, so tag cardinality stays bounded.
- **Blob listing under naming-convention plugins.** `PostgreSqlBlobStore.ListAsync` failed with
  "The required column 'is_prefix' was not present in the results of a 'FromSql' operation" on any
  context using EFCore.NamingConventions' `UseSnakeCaseNamingConvention`: the listing SQL hard-coded
  `"Entry"`/`"IsPrefix"` result aliases while the ad-hoc `SqlQueryRaw` row mapping — where model
  conventions still apply — expected the rewritten `entry`/`is_prefix` columns. The aliases are now
  resolved from that same ad-hoc mapping (via `IAdHocMapper`, the service EF's query pipeline itself
  uses), so the SQL and the materializer cannot diverge under any naming convention. The blob tables
  themselves were never affected — `UseElarionBlobStorage` names them explicitly.

## [0.2.6] - 2026-07-21

### Changed
- **Per-connection sessions and a single framer emit path (ADR-0067, breaking).** Both connection
  adapters' handlers are now factories: `TcpConnectionHandler`/`WebSocketConnectionHandler` have one
  member, `CreateSessionAsync`, which runs before any byte is exchanged, performs the
  binding-configuration lookup, and creates a per-connection `TcpConnectionSession`/
  `WebSocketConnectionSession` owning `Settings`, `AuthenticateAsync`, and `CreateProtocol`. Returning
  `null` is a new early reject (TCP closes the socket; WebSocket answers `403` before accepting).
  Per-connection state — the binding row, a stateful framer, key material derived during the
  handshake — lives in typed session fields instead of racing on the singleton handler, which is what a
  mid-stream **encryption toggle** needs: the session creates its cipher framer, returns it via
  `Settings`, hands it typed to the codec, and the codec flips it after awaiting the mode-switch send.
  `TcpMessageFramer` now has a single abstract emit path: `BeginMessage`/`CompleteMessage` (payload is a
  writable span for same-length in-place transforms — encrypt in place, backfill the tag into the
  reserved prologue); `WriteMessage` became a non-virtual base convenience over the same pair, so
  framing/cipher logic is written exactly once and applies on every send route (the uncontended send
  paths remain 0 B/op at raw-write parity, re-measured). `TryReadMessage` may return framer-owned
  memory (a decrypted payload cannot slice the receive buffer); the reader's malformed-framer guard now
  bounds only slices aliasing its own array. `InMemoryTcpLink.Start` gained a `clientFramer` parameter —
  stateful framers need per-end instances; the two ends of a link never share framing state.
  Migration: split each handler into a factory + session (move `ConfigureConnectionAsync`'s result to
  the session's `Settings`), and delete `WriteMessage` overrides whose bytes match the
  `BeginMessage`/`CompleteMessage` pair (length-changing framings such as byte-stuffing are no longer
  expressible — escape in the codec, as delimiter framing already required).

### Added
- **Producer-owned hot-state buffering primitives (ADR-0069).** `Elarion.Buffering` gains two additive
  siblings for application-owned in-memory hot state at gameplay/telemetry rates — the traffic ADR-0066
  scoped out of the handler pipeline. `BoundedMpscQueue<T>` (`T : struct`) is a fixed-capacity,
  array-backed, lock-free queue (Vyukov's bounded algorithm) for many producers and one consumer:
  `TryEnqueue`/`TryDequeue` never block and never allocate, a full queue returns `false` (the caller
  owns the backpressure policy per message class), ordering is FIFO per producer, and dequeued slots
  are cleared when `T` carries references. `StagedBatchFlusher<TBatch>` is a single-flight ownership
  handoff between a producer staging into one preallocated batch object and a background writer
  draining it through an async delegate: the producer touches the batch only while `IsIdle`,
  `TrySubmit` transfers ownership without blocking or allocating (`false` = skip-and-retry; dirty flags
  carry state to the next sweep), a throwing write drops that batch's staged content to `onFlushError`
  without tearing down the loop or leaking ownership, and `DisposeAsync` drains uncancelled (optional
  `DisposeTimeout`). Both hot paths are pinned by zero-allocation tests; the data-rate-shaping page
  gained a selection table across the four family primitives.
- **Contract-set registration for module-less infrastructure seams (ADR-0070).** A new
  `[GenerateContractSetRegistration(typeof(TContract))]` attribute (in `Elarion.Abstractions`, applied to a
  host-authored `static partial IServiceCollection` extension method) triggers
  `ContractSetRegistrationGenerator` to implement that method by composing **every implementation of the
  contract declared in the same assembly** via `TryAddEnumerable` — the module-less counterpart to
  `[Service]` for infrastructure seams (protocol packet bindings, codec catalogs, pipeline stages) that
  live in host assemblies with no `[AppModule]`. The host names, places, and calls the method from its
  composition root; no bootstrapper invokes it and no configuration gates it, so a transport's routing
  table cannot be silently emptied by a disabled module, and calling it twice never duplicates the set.
  Discovery is compilation-local and deterministic. New diagnostics `ELSG014`–`ELSG019` (invalid contract
  kind/open generic, empty set, duplicate declaration, generic implementation, `[Service]` overlap,
  invalid method shape).
- **EF-free unit of work for the SQL tier (ADR-0058 addendum).** `Elarion.Sql` now implements the
  provider-neutral `IUnitOfWork` seam, so the framework `TransactionDecorator` wraps a command handler's
  raw-SQL writes in one atomic commit/rollback on an EF-free / NativeAOT host — previously such a host fell
  back to the core no-op unit of work and a failed multi-write command was never rolled back. New
  `ISqlSession` is the scoped ambient connection (the SQL analogue of EF's shared scoped `DbContext`) that a
  handler injects; `SqlUnitOfWork` opens the transaction on it with the same semantics as
  `EfUnitOfWork<TDbContext>` (nested handlers join via a savepoint; best-effort `SET LOCAL lock_timeout` on
  Npgsql; no change-tracker flush). Register with `AddElarionSqlUnitOfWork()` (transactional) or
  `AddElarionSqlSession()` (session alone, per-call auto-commit). Which data source a session opens from is
  the `ISqlDatabase` seam (the application database handle) — the single source of truth, registered explicitly (two-step, like
  the EF tier's `AddDbContext` + `AddElarionUnitOfWork<TDbContext>`): `AddElarionSqlDatabase(sp => …)` builds
  and owns a `DbDataSource`, `AddElarionSqlDatabase()` wraps one already in the container, and
  `AddElarionSqlDatabase<T>()` routes per request (tenant database, read replica). The tier resolves
  the handle and nothing else, so there is no ambient `DbDataSource` it assumes. Beyond feeding the scoped
  session, the handle is directly usable: `db.OpenSessionAsync(ct)` opens an owning one-shot session
  (autonomous per-call semantics) — the one-call path for singleton-eligible handlers, which cannot inject
  the scoped `ISqlSession` — and `db.BeginTransactionAsync(ct)` opens the transactional variant, an
  `ISqlTransaction : ISqlSession` whose statements commit or roll back together (commit explicitly; dispose
  without commit rolls back, mirroring the unit-of-work scope; optional isolation level). `OpenSessionAsync`
  returns `ISqlOwnedSession : ISqlSession`, which can also begin a **deferred** transaction later on the
  **same** connection (`session.BeginTransactionAsync(...)`) — read first, then commit atomically, no second
  connection; after commit/rollback the session continues autonomously. Commit and begin-transaction
  deliberately live only on `ISqlTransaction`/`ISqlOwnedSession`, never on `ISqlSession` itself, so a scoped
  handler can neither commit nor open transactions out from under the framework decorator. Migration for handlers that injected `NpgsqlDataSource`/`DbDataSource` directly:
  the whole change is the injected type — replace it with `ISqlDatabase` and open sessions instead of
  connections (`OpenSessionAsync` deliberately lives on the handle, not on `DbDataSource`, so tenant/replica
  routing applies). (For preview-package consumers: `ISqlDatabase`/`AddElarionSqlDatabase` were briefly
  published as `IElarionSqlDataSourceProvider`/`AddElarionSqlDataSource*`.) Covered by Docker-gated
  integration tests against real PostgreSQL.
- **`Elarion.Sql.PostgreSql` — one provider package for the whole EF-free PostgreSQL tier.** The single
  `AddElarionPostgreSql(connectionString, configure?, advisoryLockKey?)` picks PostgreSQL for **every**
  subsystem at once: it registers one central `NpgsqlDataSource` (the shared core, EF Core's `DbContext`
  analogue — command logging wired from DI), the `ISqlDatabase` handle the session opens from, and
  the `IMigrationDatabaseFactory` the migration runner resolves; an `NpgsqlDataSource` overload wraps a
  host-built source. The subsequent registrations are provider-neutral — `AddElarionSqlUnitOfWork()` (access)
  and the migration core's new `AddElarionMigrations(configure)` (schema) — so swapping databases is a
  one-line change. This package now contains all PostgreSQL-specific code for the tier, including the migration
  engine (session advisory lock, history table, statement splitter). `Elarion.Sql` and `Elarion.Migrations`
  stay Npgsql-free.
- **Self-typed request markers and inferred dispatch (ADR-0065).** `Elarion.Abstractions` adds optional
  generic marker forms — `IRequest<TSelf, TResponse>`, `ICommand<TSelf, TResponse>`,
  `IQuery<TSelf, TResponse>`, and `IStreamRequest<TSelf, TItem>` — that declare a request's response type
  on the request itself (`record Query(Guid Id) : IQuery<Query, Response>`). `IHandlerSender.SendAsync`,
  `HandlerInvoker.InvokeAsync`, `StreamHandlerInvoker.InvokeAsync`, and `ConnectionHandlerInvoker` gain
  overloads that infer **both** generic arguments from such a request —
  `await sender.SendAsync(new GetClient.Query(id), ct)` — while staying fully static and AOT-clean (the
  same `IHandler<,>` DI resolution; no reflection, registry, or boxing). Marker-free requests keep the
  explicit two-generic overloads. A new `RequestMarkerAnalyzer` enforces the marker contract at build
  time: `ELREQ001` (error) when a marker's `TSelf` names a different type, `ELREQ002`/`ELREQ003`
  (warnings) when a handler's response or stream item drifts from the marker's declared type.

### Changed
- **SQL tier: one convenience surface, on `ISqlSession`; the raw-`DbConnection` extensions are internal
  (breaking).** Field feedback showed the two look-alike surfaces diverged silently: `connection.InsertAsync(row)`
  compiled identically to `session.InsertAsync(row)` but skipped unit-of-work enlistment. The query/write
  surface (including the explicit-mapper overloads) now lives only on `ISqlSession`, and the former
  `DbConnection` extensions are internal plumbing. Code that owns its connection bridges with the new
  `connection.AsSqlSession(transaction?)` — a cheap non-owning view that binds the transaction decision once
  at wrap time (no per-call `transaction:` parameter anywhere), so an un-enlisted write is no longer
  representable. Singleton-eligible handlers keep their pattern: hold the `DbDataSource`, open a connection
  per operation, wrap with `AsSqlSession()` for explicitly-autonomous per-call semantics. Migration:
  `connection.QueryAsync<T>(…)` → `connection.AsSqlSession().QueryAsync<T>(…)` (wrap once per connection
  scope); `connection.ExecuteAsync(sql, tx)` → `connection.AsSqlSession(tx).ExecuteAsync(sql)`.
- **`Elarion.Migrations.PostgreSql` is retired; its code moved into `Elarion.Sql.PostgreSql` (breaking).** The
  provider-named `AddElarionPostgreSqlMigrations(connectionString | dataSource, configure)` is replaced by the
  single `AddElarionPostgreSql(connectionString)` (provider choice) plus the neutral
  `AddElarionMigrations(configure)`. The migration core adds an `IMigrationDatabaseFactory` seam and the neutral
  `AddElarionMigrations`; `MigrationOptions` became a concrete type, and the PostgreSQL advisory-lock key moved
  from `PostgreSqlMigrationOptions` (deleted) to an `AddElarionPostgreSql` argument. The `PostgreSqlMigrationRunner`
  façade remains for direct/non-DI construction (now taking `MigrationOptions`). Migration:
  `AddElarionPostgreSql(cs)` + `AddElarionMigrations(o => o.AddScripts(...))`.
- **`Elarion.Migrations.Sqlite` is retired; SQLite is now a full provider in `Elarion.Sql.Sqlite` (breaking).**
  Mirroring `Elarion.Sql.PostgreSql`, the single `AddElarionSqlite(cs)` picks SQLite for every subsystem — a
  `DbDataSource` over `Microsoft.Data.Sqlite` (which ships none; a small `SqliteDataSource` supplies it) plus the
  `ISqlDatabase` **and** the migration factory. `AddElarionSqliteMigrations(cs, configure)`
  became `AddElarionSqlite(cs)` + the neutral `AddElarionMigrations(configure)`. So the EF-free **access tier now
  runs on SQLite too**: `AddElarionSqlite()` + `AddElarionSqlUnitOfWork()` + `AddElarionMigrations()`, the exact
  SQLite counterpart to PostgreSQL (the `[SqlRecord]` mappers are provider-portable; `SqlUnitOfWork` already
  gates its PostgreSQL `lock_timeout`). `SqliteMigrationOptions` (empty) was deleted; the `SqliteMigrationRunner`
  façade now takes `MigrationOptions`.
- **`Elarion.Sql` data access is now `ISqlSession`-based; the `DbDataSource` query/write extensions are
  removed (breaking).** The query/write convenience surface (`QueryAsync`, `QueryFirstOrDefaultAsync`,
  `QuerySingleOrDefaultAsync`, `QueryUnbufferedAsync`, `ExecuteAsync`, `ExecuteScalarAsync`, `InsertAsync`,
  `InsertManyAsync`) no longer has `DbDataSource` overloads — it lives on `ISqlSession` (the transaction-aware
  handler entry point) and the `DbConnection` primitive it delegates to (for DI-free / NativeAOT hosts,
  tooling, and tests that own their connection via `dataSource.OpenConnectionAsync(ct)`). A per-call-pooled
  receiver could never join a transaction, so a handler that used it silently opted out of atomic commits;
  removing it makes the correct path the only path. Migration: inject `ISqlSession` and call
  `AddElarionSqlUnitOfWork()`/`AddElarionSqlSession()`; the call sites are unchanged. The EdgeTelemetry sample
  handlers moved from `NpgsqlDataSource` to `ISqlSession`.
- **`ConnectionHandlerInvoker` is now bound per connection (ADR-0065).** The static entry points are
  replaced by a sealed instance class constructed once with `(IServiceProvider, IClientConnectionSink)`:
  `var invoker = new ConnectionHandlerInvoker(services, connection);` then
  `await invoker.InvokeAsync(decoded, ct)` (inferred) or `invoker.InvokeAsync<TRequest, TResponse>` /
  `invoker.InvokeStreamAsync` / `invoker.InvokeNamedAsync(dispatcher, name, request, ct)`. Context
  enrichment moved to explicit `(request, enrichContext, ct)` overloads, so plain calls no longer need a
  named `ct:` argument. Per-dispatch semantics are unchanged: the sink's snapshot is still captured
  exactly once per call before enrichment, and framework identity entries still cannot be spoofed.
- **Hardened TCP connection runtime (ADR-0053).** The TCP adapter now owns the full secure-establishment
  and delivery lifecycle: optional **TLS before framing** (`TcpServerTlsOptions`/`TcpClientTlsOptions` over
  explicit BCL authentication options, fail-closed platform validation, separate handshake timeout, no
  plaintext fallback), **atomic one-way identity promotion** (`IClientConnectionRegistry.PromoteAsync` over
  a revisioned immutable `ClientConnectionState` snapshot — anonymous → authenticated exactly once, inputs
  cloned and bounded, client-event subscriptions disposed so peers resubscribe under the new identity), a
  **deterministic close lifetime** (internal `Open → Closing → Closed` controller: first close reason wins,
  codec `OnClosedAsync`/unregistration/disposal run exactly once, and endpoint shutdown gracefully closes,
  waits `ShutdownGracePeriod`, force-aborts stragglers, then awaits every connection task — never
  abandoning one), and a **bounded FIFO outbound writer** (`MaxPendingSends` admission that fails
  deterministically with `TcpSendQueueFullException` before allocating, completion only after the physical
  stream write, cancellation withdrawal before activation, connection abort on mid-write cancellation, and
  pooled frame buffers that never retain the largest frame). Under contention the drainer coalesces queued
  frames into one physical write — benchmarked at 0.65× the raw-socket floor with four producers and 0 B
  per uncontended send — and total inbound/outbound frame limits count complete wire bytes. Frame limits,
  send capacity, and TLS policy are all overridable per connection. `ConnectionHandlerInvoker` (in
  `Elarion`) dispatches decoded connection traffic through the existing typed/streaming invokers with
  spoof-proof identity seeding and `HandlerTransports.Connection` route filtering, and
  `ConnectionPendingRequests.SendAndWaitAsync` packages the register-before-send correlation pattern.
  Telemetry: `connection.identity_promotions` on the kernel meter and a new bounded-vocabulary
  `Elarion.Connections.Tcp` meter (TLS handshake seconds, failure stages, graceful/forced closes, outbound
  pending/saturation, idle events).
- **gRPC request-driven server streaming (ADR-0063).** `Elarion.Grpc` now adapts the existing cold
  `IStreamHandler<TRequest,TItem>` seam through `GrpcStreamHandlerInvoker`, preserving principal and exact
  `ServerCallContext` scope seeding, decorated stream-handler resolution, call cancellation, and scope
  lifetime through enumeration. Failed startup results use the existing stable `AppError` → `RpcException`
  translation before the response starts; post-start lazy enumeration faults remain terminal gRPC call
  faults. grpc-dotnet hosts use
  `ServerCallContext.InvokeElarionStreamAsync<TRequest,TItem>(request)` after
  `services.AddGrpc().AddElarion()`. Client and duplex streaming remain deliberately out of scope.

### Fixed
- **`TcpMessageFramer` contract docs: payload only, on both sides.** Field feedback showed the framing docs
  could be read as if `TryReadMessage`'s `message` / `WriteMessage`'s `payload` included the wire framing
  (header/reserved prologue). The XML docs and the connections capability page now state the contract
  explicitly — `message` is the payload slice with framing already excluded (`consumed` accounts for the
  full wire span; don't subtract the header again), and `WriteMessage` receives unframed payload and
  prepends its own framing — with a custom-framer example.

## [0.2.5] - 2026-07-15

### Added
- **Unary gRPC transport adapter (ADR-0063).** New **`Elarion.Grpc`** is a host-neutral
  package whose only gRPC dependency is `Grpc.Core.Api`: the injected `GrpcHandlerInvoker`
  primarily takes an already-mapped application request plus the exact `ServerCallContext` and returns the
  application response; a convenience overload retains inline protobuf/application mapper lambdas.
  `IGrpcPrincipalFactory` captures host
  authentication once instead of repeating it per method. The invoker seeds a fresh dispatch scope, flows
  cancellation, and invokes the decorated handler chain through `HandlerInvoker`. Failed `Result<T>` values
  use the replaceable `IAppErrorTranslator<RpcException>` seam; the default `GrpcAppErrorTranslator` has stable
  status mapping and an `elarion-error-kind` trailer. `AddElarionGrpcTransport(...)` registers these host-neutral adapter
  services with `TryAdd` semantics—it never configures a gRPC host. No generated proto contracts, reflection
  field mapping, `HandlerTransports` flag, rich validation protobuf details, or streaming ship in phase one.
  The recommended grpc-dotnet host path is the companion **`Elarion.Grpc.AspNetCore`** package:
  `services.AddGrpc().AddElarion()` adopts `HttpContext.User`, and
  `ServerCallContext.InvokeElarionAsync<TRequest,TResponse>(request)` uses the call's `RequestServices`,
  removing constructor, principal, and mapping-delegate plumbing while preserving explicit
  protobuf/application mapping in the service method.
- **The SQL migration runner is now database-neutral, with a SQLite provider** (ADR-0060). The EF-free
  (NativeAOT) migration runner splits into `Elarion.Migrations` — the database-neutral engine (script
  discovery, SHA-256 normalized checksums, versioning, out-of-order/repeatable planning, the roll-forward
  `MigrationRunner`, and the `IMigrationDatabase`/`IMigrationSession` provider seam; contains no driver) —
  plus per-engine provider packages. `Elarion.Migrations.PostgreSql` becomes a thin provider (its public
  API — `AddElarionPostgreSqlMigrations` / `PostgreSqlMigrationRunner` — is unchanged), and the new
  **`Elarion.Migrations.Sqlite`** provider (`AddElarionSqliteMigrations` / `SqliteMigrationRunner`) targets
  the single-node / edge tier over `Microsoft.Data.Sqlite`. All roll-forward / no-repair / failed-row policy
  lives in the neutral core, so providers cannot drift on it. SQLite serializes concurrent runners with a
  per-file in-process lock (SQLite is single-node — one file per node; a whole-connection
  `locking_mode = EXCLUSIVE` is rejected because two connections deadlock promoting to exclusive), its full
  transactional DDL keeps the history-row-commits-with-its-script invariant identical, and its rarely-needed
  `no-transaction` path runs in autocommit (`CommandTimeout` is not applicable — SQLite has no server-side
  statement timeout). This amends ADR-0057's "PostgreSQL only" positioning while preserving its doctrine: a
  new database engine is a new **provider package**, never a dialect flag on one runner.

### Changed
- **The two always-on handler decorators are merged into one `ObservabilityDecorator`** (ADR-0059). Every
  generated handler was wrapped by an always-on, always-adjacent pair — context enrichment just inside
  tracing; they are now a single outermost `ObservabilityDecorator` (`Elarion.Pipeline`) over a stateless
  `HandlerObservability` core, removing one object allocation per handler resolution on the hot path
  (`ResolveScopedAndCall` 496 B → 472 B in the pipeline benchmark) with identical spans, metrics, and log
  scopes. The `elarion.handler.pipeline` diagnostic tag now lists one `Observability` entry where it
  previously listed `ContextEnrichment,Tracing`. This reverses the ADR-0033 "fold enrichment into tracing"
  rejected alternative, whose package-dependency objection ADR-0034 had since made moot. Internal decorator
  types only — no application code changes.

### Fixed
- **RFC 7807 error responses work with reflection off, out of the box.** `AddElarionHttpJson()` now also
  registers ASP.NET's ProblemDetails services (`AddProblemDetails()`), whose source-generated
  `ProblemDetailsJsonContext` is what lets the `ElarionHttpResults` error legs (`Results.Problem`/
  `Results.ValidationProblem`) serialize under `JsonSerializerIsReflectionEnabledByDefault=false`.
  Previously every `AppError` response 500'd on a reflection-off (NativeAOT) host unless the host called
  `AddProblemDetails()` itself; a host's own `AddProblemDetails(configure)` still composes in either order.
- **Framework-wide audit fix pass.** A deep concurrency/correctness audit across all packages, with
  regression tests throughout. Highlights: `StreamHub` no longer wedges permanently when a Wait-mode
  subscriber unsubscribes under a blocked publish; user-scoped handler-cache entries are additionally
  stamped with the global tag so a default `[CacheInvalidate]` actually evicts them; the in-memory
  staged-upload store no longer corrupts a blob after a mid-chunk client disconnect, and the PostgreSQL
  staged store stops re-reading the whole staged payload on every HEAD/append (O(n²) → O(n)); the
  in-memory scheduler keeps recurring chains single and intact across variable resyncs, occurrence
  cancels, one-time schedules, and shutdown/slot-grant races; the idempotency claim `lock_timeout` no
  longer bleeds into business statements (and is applied in nested units of work); PostgreSQL
  LISTEN/NOTIFY listeners survive half-open connections via a bounded-wait liveness probe and send the
  re-query hint on every establishment; client-event lifecycle callbacks are serialized per topic/scope;
  actor facade calls honor `CallTimeout` during bounded-mailbox enqueues, `StopAsync` can no longer leak
  a racing activation, and snapshot-conflict retries carry provenance (a nested actor's conflict no
  longer re-runs the outer turn); the role-holder proxy bounds connect/response-header waits (503 instead
  of hanging); handler discovery no longer silently skips consumer namespaces containing "Decorators";
  duplicate `[AppModule]` names are now reported as `ELMOD006` instead of crashing generation; keyset
  cursor decoding and `ElarionFile` base64 payloads report malformed client input as 400-class errors
  instead of 500s; the TypeScript client generator preserves nullable array items, parenthesizes enum
  array types, and rejects cyclic `$ref` schemas instead of overflowing the stack. Plus many smaller
  hardening, diagnostics, and documentation fixes from the same audit.
- **Audit records survive commit-phase failures.** `IAuditTrail.RecordAsync` now reports whether the
  success record is durable or enlisted in the ambient transaction (`AuditRecordDurability`); the EF sink
  promotes the audit scope to recorded only once the commit succeeds, so a command that fails at COMMIT
  gets its detached failure record instead of leaving no audit trace.
- **Actor activation replacement is serialized on the predecessor's drain.** A replacement activation
  for the same key no longer constructs/loads while the old activation's `OnDeactivateAsync` is still
  running (exclusive-resource actors can no longer observe a double-hold); a hung deactivation proceeds
  after the new `ActorOptions.DeactivationTimeout` (default 30 s) with a warning. PostgreSQL actor
  snapshots now mint lineage-unique starting versions, closing an ETag ABA where a clear+recreate could
  let a stale activation silently overwrite a different snapshot lineage.

### Changed
- **`IClientConnectionSink.InvokeAsync` is bounded by default.** New kernel option
  `ElarionConnectionsOptions.DefaultInvokeTimeout` (default 30 s, `null` = no default) applies when a
  call carries no per-call `ClientInvokeOptions.Timeout`; codecs are notified of connection teardown via
  the new `IClientConnectionProtocol.OnClosedAsync` seam member, so pending invokes fault instead of
  hanging. TCP listeners gain an optional `MaxConcurrentConnections` cap.
- **The default authorization denial message is now generic** ("Access denied.") instead of echoing the
  unmet permission/role/policy name; the unmet requirement is logged at debug level and
  `AuthorizationOptions.ForbiddenMessageFormat` restores the detailed message.
- **A disabled scheduler rejects runtime enqueues** (`InvalidOperationException`) instead of queueing
  jobs unboundedly; descriptor-declared jobs are unaffected.
- **New diagnostic `ELPIPE004`** warns when a retrying `[Resilient]` command handler lacks
  `[Idempotent]` (a timed-out attempt's uncancellable commit can complete while the retry re-executes
  the command). **Breaking:** `AddElarionIdentity` drops its unused `TKey` type parameter.

### Added
- **PostgreSQL SQL migration runner for EF-free (AOT) hosts (ADR-0057).** New package
  **`Elarion.Migrations.PostgreSql`** (`IsAotCompatible`; deps: `Npgsql` + `Microsoft.Extensions.*`
  abstractions only) — the AOT tier's schema tool; EF applications keep EF Core migrations, and the
  runner ships no Elarion framework-table scripts. Scripts are embedded resources
  (`V{version}__{description}.sql` / repeatable `R__{description}.sql`, timestamp versions recommended)
  discovered from the assembly manifest with fail-closed, total validation (malformed names, duplicate
  versions, undecodable content, and unknown directives each fail naming the resource). Checksums are
  **SHA-256 over BOM-stripped, CRLF→LF-normalized content**, so line-ending churn can never invalidate
  an applied script. Execution: one dedicated connection under a **session-level** `pg_advisory_lock`
  (a crashed runner releases it with its connection; concurrent startups serialize and no-op), each
  versioned script in its own transaction with its `elarion_schema_history` row committing **in that
  same transaction** — a failed transactional migration leaves no history row, so no repair command
  exists. `-- elarion: no-transaction` opts a script out for DDL PostgreSQL forbids in a transaction
  (`CREATE INDEX CONCURRENTLY`), executed statement-by-statement; only such a failure records an
  explicit failed row, fail-closing subsequent runs until
  `IMigrationRunner.ResolveFailedAsync(version, Retry | MarkApplied)` resolves it. Out-of-order policy
  defaults to `Warn` (applied, logged, recorded in true execution order; `Deny` opt-in); adopting an
  existing database is explicit-only via `BaselineAsync`; undo, placeholders, and non-PostgreSQL
  dialects are rejected by design. `AddElarionPostgreSqlMigrations(connectionString | dataSource,
  o => o.AddScripts(assembly, prefix))` registers the runner plus a hosted service that migrates before
  the host reports ready and fails startup on error (`ApplyOnStartup = false` opts out). Documented in
  the new [SQL migrations](docs/capabilities/migrations.mdx) capability page.
- **Data-rate shaping helpers (ADR-0055).** `Elarion` core gains the `Elarion.Buffering` namespace with
  the two primitives every telemetry gateway hand-rolls between "device produces samples" and
  "database/UI consume them" — BCL-only, no DI registration, `TimeProvider`-driven for deterministic
  tests, both flushing on `DisposeAsync` so shutdown writes the tail instead of dropping it.
  **`WriteBehindBuffer<T>`** accumulates loss-tolerant samples and flushes batches through an async
  delegate (the natural body: ADR-0051 `ExecuteInsertAsync`) when `MaxItems` or `FlushInterval` is
  reached, whichever first; bounded past `Capacity` by dropping the oldest (`DroppedCount` meters the
  pressure); flushes are single-flight (work arriving mid-flush coalesces into the next drain pass);
  a failed flush drops its batch — rethrown from the explicit `FlushAsync`, routed to the optional
  `onFlushError` callback on background/dispose flushes. **`KeyedConflater<TKey, TValue>`** is the
  live-visualization primitive: `Post(key, value)` is latest-wins per key with at most one emit per
  `MinInterval` (leading edge immediate on an idle key, trailing edge for the conflated latest — a
  quiet key always publishes its final value, never ending on a stale one); emissions for one key never
  overlap, idle keys retire automatically, and publish failures drop to the optional `onPublishError`
  callback (at-most-once hints, matching the client-event contract). Deliberately just these two shapes —
  needs beyond them (windows, joins, replay) are the trigger for a real reactive library, adopted whole.
- **Device identity and provisioning (ADR-0054).** Two new packages own the identity chain every device
  gateway otherwise hand-rolls — exactly where mistakes are security-relevant. **`Elarion.Devices`**
  (BCL crypto only, AOT-compatible): `IDevicePairingService` issues single-use, TTL-bounded pairing
  codes (CSPRNG over a Crockford-style human-typeable alphabet, validated normalization-stable and
  duplicate-free; the device id is pre-assigned at issue so the issuer can attach it to domain state)
  and redeems them atomically for a freshly minted per-device symmetric key — codes are stored
  SHA-256-hashed, unknown/expired/used redeems are indistinguishable, and redeeming a code issued for
  an already-provisioned device id **rotates** its key (issuing that code is the re-key
  authorization). `HmacChallengeVerifier` runs the connect-time handshake (per-connection CSPRNG
  nonce, constant-time HMAC-SHA256 verification, unknown ids pay the same MAC cost as known ones) and
  returns the device `ClaimsPrincipal` (`DevicePrincipal` — stable claim shape so
  `[RequirePermission]` and auditing work unchanged), shaped to drop into a
  `WebSocketConnectionHandler`/`TcpConnectionHandler` authenticator as ticket inputs. Stores sit
  behind `IDeviceKeyStore`/`IPairingCodeStore`; the in-memory pair is an explicit opt-in
  (`AddElarionInMemoryDeviceIdentityStores`) — durable identity never gets a silent volatile default.
  **`Elarion.Devices.EntityFrameworkCore`** ships the durable stores (`elarion_device_keys`,
  `elarion_device_pairing_codes`) with change-tracker-free writes on a fresh DI scope per operation;
  the pairing-code claim is one `DELETE … RETURNING`, so concurrent redeems are single-winner across
  nodes. Tables map via `modelBuilder.UseElarionDeviceIdentity()` or `[GenerateElarionDeviceIdentity]`
  (bundled generator; `ELDEV001` when `[GenerateDbSets]` is missing);
  `AddElarionDeviceIdentityEntityFrameworkCore<TDbContext>()` registers the whole chain.
- **Ordered streams (ADR-0052).** The ordered, completable tier next to client events, for when element
  identity matters and a single live producer owns the sequence. `Elarion` core gains
  `Elarion.Streams.StreamHub<T>` — a hot, ordered in-memory broadcast (BCL-only: Channels +
  `IAsyncEnumerable<T>`) with atomic replay-then-live (`ReplayCapacity` ring, default 1 =
  `BehaviorSubject`), `ResumeAfterSequence` resume (a gap beyond the ring is a visible sequence jump,
  never a silent hole), per-subscriber overflow strategy (`DropOldest`/`Wait`/`Cancel` →
  `StreamLaggedException`), and `Complete`/`Fail`. An `[Actor]` method returning `IAsyncEnumerable<T>`
  now becomes a **facade stream** (the Orleans 7+ grain-interface shape): the attach runs as a mailbox
  turn, enumeration off the mailbox, one subscription per enumeration; a live enumeration **retains the
  activation** against idle passivation (refCount lifetime — a streaming-only actor never loses its
  stream mid-flight; correctness passivations still complete hubs and start a new sequence epoch);
  ELACT012 rejects `CancellationToken` parameters and `[ConsumeEvent]` on stream methods. `Elarion.AspNetCore` adds
  `MapElarionStream<T>(route, subscribe)` — the SSE leg with `id:` = sequence, so the browser's automatic
  `Last-Event-ID` reconnect (or `?after=`) resumes from the producer's replay ring. Client events remain
  the default push tier; `samples/LiveQuotes` now ships both side by side
  (`curl -N /quotes/ELN/stream`).
- **PostgreSQL bulk insert (ADR-0051).** Two new packages bring an EF-native bulk path:
  **`Elarion.EntityFrameworkCore.BulkOperations`** (provider-neutral) adds `ExecuteInsertAsync` over
  `DbSet<T>` — set-based and non-tracking like EF's `ExecuteUpdate`/`ExecuteDelete` family, aligned with
  the dotnet/efcore #27333/#29897 design sketches: `IEnumerable<T>` + streaming `IAsyncEnumerable<T>`
  overloads, joins the ambient `Database.CurrentTransaction`, store-generated columns omitted and never
  fetched back, value converters honored, complex properties (value objects) flattened with null
  propagation, TPH discriminators written per set, and unsupported shapes (TPT, owned types, complex
  collections, shadow properties) failing loud before the database is touched.
  **`Elarion.BulkOperations.PostgreSql`** implements the `IBulkInsertProvider` seam over binary
  `COPY … FROM STDIN`, registered EF-natively on the options builder
  (`options.UseNpgsql(…).UseElarionPostgreSqlBulkOperations()`, no app-DI wiring) and running on the
  context's own connection (all-or-nothing, rolls back with the caller's transaction). Compiled
  per-column typed writers (converters inlined, cached per model) put it at raw-`NpgsqlBinaryImporter`
  parity in time *and* allocations — ~12× `SaveChanges` at 100k rows with ~0.5% of its allocations,
  benchmarked against EFCore.BulkExtensions (MIT fork), linq2db, and PhenX in `tests/Elarion.Benchmarks`
  (`--filter "*BulkInsert*"`, real PostgreSQL via Testcontainers). Opt-in upsert via the options bag:
  `OnConflict = DoNothing`/`Update` stages the COPY through a per-call temp table and merges with
  `ON CONFLICT` (target defaults to the primary key; `ConflictProperties` selects an alternate unique
  constraint, validated against the model) — the default direct path is untouched.
- **Producer-side subscription lifecycle for client events — initial values and interest.** A topic can
  now declare an `IClientEventSubscriptionObserver` (`[SubscriptionObserver<T>]` on the contract, or
  `ObserveSubscriptions<T>()` on the topic options) with deliberately Rx-shaped semantics:
  `OnSubscribedAsync` hands the producer a **per-subscriber sink** — greet the new subscriber with the
  current value (the `BehaviorSubject` pattern, producer-controlled) and the stream becomes
  self-converging: "last known value + everything since", on one connection, re-greeted on every
  reconnect; `OnInterestChangedAsync` is `RefCount` with a linger-debounced last-watcher departure
  (default 5 s — a browser reload never bounces an upstream connection). The pull sibling
  `IClientEventInterest.HasSubscribers(topic, scope)` lets producers (actors especially) skip work nobody
  observes — safe because the greeting covers late arrivals. Interest is node-local by design and
  authoritative for actor-fed topics via the ADR-0050 home routing. `samples/LiveQuotes` dogfoods it:
  unwatched symbols publish nothing, new subscribers converge from the greeting, and the dashboard drops
  its reconnect re-fetch.
- **`[AllowAnyResource]` — declare a client-event topic's resource segment a routing key.** Resource-scoped
  subscriptions stay fail-closed by default, but a topic whose resource merely selects which events to
  receive (a stock symbol, a public room id — not an entitlement) now declares that on the contract
  (`[AllowAnyResource]`, or `AllowAnyResource()` on the topic options): callers passing the topic's
  requirements subscribe to any resource without the `IClientEventSubscriptionAuthorizer` seam. Per-topic
  by design — the authorizer seam is global, so a blanket `return true` implementation would silently open
  every future entitlement-scoped topic; the seam now stays reserved for genuine per-resource entitlement
  checks. The generator flows the attribute into the topic registration, and `samples/LiveQuotes` drops its
  allow-all authorizer for the declaration.
- **The role-holder proxy (ADR-0050) — an in-app ingress rule for homogeneous fleets.**
  `app.UseElarionRoleHolderProxy("actors", "/quotes", …)` lets every instance serve the listed path
  prefixes by transparently forwarding them to the current role-lease holder when the instance is not
  it — so `--scale app=N` works out of the box for single-homed actors' endpoints, one hop slower
  off-home, until a load balancer takes over (the prefix list maps 1:1 onto that ingress rule). Routing
  happens **before** anything executes locally (no double-execution hazard), bodies and SSE stream
  through, auth headers replay verbatim (same app on both ends), and failure modes are bounded: one hop
  ever (`Elarion-Role-Proxied` loop guard), holder unknown/unreachable or mid-failover →
  `503 + Retry-After`, no retries or queueing. Zero cost when unused or when no role lease is
  registered (the call installs nothing — single-instance mode). Supporting pieces: the lease row now
  carries the holder's advertised address (`RoleLeaseOptions.AdvertisedAddress`, or the new
  `IInstanceAddressProvider` seam with `AddElarionInstanceAddress()` auto-detecting from the server's
  bound endpoints), exposed as `IRoleLease.CurrentHolderAddress`.
- **`samples/LiveQuotes` — the realtime middle-ground sample.** A simulated market-data feed (~100
  ticks/s) streamed through single-homed, per-symbol in-memory actors that conflate to human-readable
  rates and push resource-scoped client events to browsers over SSE — zero database, zero broker, one
  `dotnet run`. Demonstrates actor "shape 2" end-to-end (feed as a hosted service calling typed facades
  in-process — deliberately not integration events; sequence-guarded ordering; conflation;
  converge-then-stream on the client) with clock-deterministic, Docker-free tests and a README covering
  the worker/web multi-node topology.

### Fixed
- **Actor facades preserve nullable reference annotations.** A method returning `Task<T?>` (or taking a
  nullable reference parameter) lost the `?` in the generated facade and work item, failing CS8603 under
  warnings-as-errors; the registration generator now renders method results and parameters with the
  nullable modifier.
- **Actor state snapshotting (ADR-0047).** Declaring an `IActorState<TState>` constructor parameter gives
  an `[Actor]` durable, snapshot-persisted state: loaded before `OnActivateAsync`, persisted only by
  explicit `WriteStateAsync` (passivation never flushes), cleared by `ClearStateAsync`, refreshed by
  `ReadStateAsync` — the members deliberately mirror Orleans' `IPersistentState<T>` so state call sites
  survive a migration unchanged. Snapshots are canonical-JSON text behind the provider-neutral
  `IActorSnapshotStore` seam; the shipped backend is the new **`Elarion.Actors.PostgreSql`** package: an
  EF-mapped `elarion_actor_snapshots` table (`jsonb` payload — actor state stays SQL-inspectable; a
  `version` column as the ETag), change-tracker-free version-guarded writes,
  `[GenerateElarionActorSnapshots]`/`UseElarionActorSnapshots` model wiring (`ELASN001`), and the
  `IActorStateReader` query-side companion (read the latest snapshot on any instance without activating).
  Snapshot **concurrency conflicts self-heal**: a conflicted turn passivates its stale activation and
  transparently re-runs once on the winning snapshot; only a second consecutive conflict surfaces
  `ActorSnapshotConcurrencyException` (every conflict logs and counts `actor.snapshot.conflicts`). The
  docs state the mandatory state-design rules (the record is the query contract; interpretation and pure
  transitions live on `TState`; side effects after the write; shape-tolerant evolution).
- **Single-homed actors (ADR-0048).** `[Actor(Placement = ActorPlacementMode.SingleHome)]` declares that an actor runs on exactly
  one instance app-wide; enforcement is the **actor home** — calls on any other instance fail immediately
  with `ActorNotHomedException` naming the holder (no call forwarding, deliberately: needing it is the
  Orleans trigger). Unenforced (with a warning) when no `IActorHomeLease` is registered, so local dev
  needs no wiring. Event delivery follows the home via the new dynamic
  **`OutboxOptions.DeliveryGate`** (per-cycle sibling of `RunDeliveryWorker`): a closed gate skips the
  cycle before anything is claimed, so a homogeneous fleet self-organizes — every instance publishes, the
  home delivers events and hosts the single-homed actors, failover moves both together.
- **Role leases — leader election on PostgreSQL (ADR-0049).** The new **`Elarion.Coordination.PostgreSql`**
  package elects exactly one instance per named role ("which instance *is* X right now") with one
  heartbeat-renewed conditional-upsert row per role (`elarion_role_leases` — the row is the whole
  membership protocol; application clock only; `IsHeld` undershoots expiry by a safety margin so the old
  holder stops before a new one can start; release-on-shutdown makes failover immediate; a database outage
  fails closed to "nobody holds"). Contract: the keyed `IRoleLease` in `Elarion.Abstractions.Coordination`;
  registration: `AddElarionPostgreSqlRoleLease<TDbContext>(o => o.RoleName = "…")` once per role;
  model wiring: `[GenerateElarionRoleLeases]`/`UseElarionRoleLeases` (`ELROLE001`). Deliberately **not** a
  distributed-lock API — coarse roles only. The actor home is its first consumer
  (`AddElarionPostgreSqlActorHome<TDbContext>()` = the `"actors"` role lease + the `IActorHomeLease`
  binding via `AddElarionActorHome`).
- **Billing sample: durable dunning.** `ClientDunningActor` dogfoods the full model — snapshot-backed
  escalation latch (survives passivation/restarts, e2e-tested), the rich-state reference shape
  (threshold/interpretation/pure transition/`SnapshotKey` on the record), and the `GetClientDunning`
  query handler reading via `IActorStateReader` without touching the actor system.
- **Outbox delivery worker is now opt-out per node (`OutboxOptions.RunDeliveryWorker`, default `true`).**
  `AddElarionOutbox<T>` previously always registered the hosted `OutboxDeliveryService`, so in a
  heterogeneous topology (e.g. web nodes with a feature module disabled plus a worker-role node hosting
  that module's consumers or actors) a publish-only node's delivery loop claimed messages whose consumers
  only exist elsewhere and parked them as unresolvable. Setting `RunDeliveryWorker = false` keeps the
  durable bus and outbox storage (publishing stays atomic with business data) but skips the worker
  registration entirely; run delivery only on the instance(s) registering **all** integration consumers.

### Fixed
- **Single-project hosts now wire their transports.** The generated bootstrapper
  (`[GenerateModuleBootstrapper]`) built its transport maps exclusively from referenced assemblies'
  Elarion manifests, so `[HttpEndpoint]`/`[Handler]`/`[ResourceFilter]` declarations living in the same
  project as the bootstrapper (Program + modules in one csproj) registered in DI but were silently absent
  from `MapElarionEndpoints`, `RegisterHandlers`, and the MCP metadata — every endpoint 404'd with no
  diagnostic. `AppModuleDiscoveryGenerator` now discovers transport handlers and resource-filter specs in
  the current compilation as well and merges them with the referenced manifests (current-compilation
  entries win deduplication), so the single-project and multi-project layouts wire identically.

## [0.2.4] - 2026-07-08

### Changed
- **Actor call path allocates ~70% less per call (ADR-0042 perf round).** Three profiling-driven
  optimizations on the actor hot path, allocation-neutral for the public API: the per-cell mailbox lock
  is replaced by a packed atomic state word (closed flag + pending count in one `long`, coordinated by
  interlocked ops — the `_gate` Monitor was the hottest contended frame); generated work items are now
  **pooled** — a rented, recycled instance backed by the new bounded `ActorWorkItemPool<T>`, so a
  completed call allocates no work-item object (the caller captures the completion `Task` before enqueue,
  so reuse is recycle-safe and — unlike an `IValueTaskSource` — keeps `AsTask()`/fan-out allocation-free);
  and actor telemetry no longer builds its span-name string when no trace listener is attached. Benchmarks:
  `Ask` 456→136 B, `Ask_Pipelined` 501→181 B, `PingPong` 488→168 B, with a ~14% faster single call.
- **Telemetry no longer allocates a span-name string when no listener is attached.** Every
  `ActivitySource.StartActivity` call across the framework interpolated its span name eagerly, before the
  listener check — allocating a string on every handler invocation, JSON-RPC/MCP dispatch, event
  publish/consume, scheduled run, and resilience-wrapped call even with tracing off. Each site now guards
  on `Source.HasListeners()` first; span names and tags are unchanged when a listener is present.

### Added
- **Opt-in cross-platform profiling for `tests/Elarion.Benchmarks`.** `--profiler EP` exports a speedscope
  flamegraph (EventPipe, no extra tooling); `ELARION_BENCH_DOTTRACE=1` emits a dotTrace snapshot. Both are
  off by default and macOS-friendly; usage is documented in `Program.cs`.

## [0.2.3] - 2026-07-07

### Added
- **Client events — near-realtime browser updates (ADR-0043).** After-commit facts projected to connected
  browsers as **at-most-once hints**: declare an `IClientEvent` wire contract in a module (topic registration
  is **generated** — `{module}.{name}`, `[ClientEvent("…")]` overrides, contract-level `[RequirePermission]`/
  `[RequireRole]` become subscribe-time requirements; diagnostics `ELCEV001`–`ELCEV003`), project the
  integration event onto it with a method-form `[ConsumeEvent]` (post-commit for free), and the browser
  converges by re-query — payloads are ids/refs, never state. `Elarion.ClientEvents` owns the opt-in topic
  catalog, canonical-JSON publisher, and the in-process registry behind the replaceable
  `IClientEventBroadcaster` seam; `Elarion.ClientEvents.AspNetCore` maps the SSE endpoint
  (`MapElarionClientEvents`, native `TypedResults.ServerSentEvents`, fail-closed subscribe-time authorization,
  `elarion.connected`/`elarion.keepAlive` control events); `Elarion.ClientEvents.PostgreSql` adds cross-node
  fan-out over `LISTEN/NOTIFY` (`AddElarionPostgreSqlClientEvents`) with an `elarion.connected` re-query
  signal after reconnect gaps. The schema exporter emits declared topics as the schema's `events` block, and
  the TypeScript client generator turns it into `events-client.ts` — a topic-typed subscription client with
  Zod-validated payloads over one `EventSource`. See the
  [client events doc](docs/capabilities/events/client-events.mdx) and
  [ADR-0043](docs/decisions/0043-client-events.md); streaming request/response support was evaluated and
  deferred in [ADR-0044](docs/decisions/0044-streaming-requests-and-responses.md).
- **In-memory actors — `Elarion.Actors` (ADR-0042).** Plain classes marked `[Actor]` become keyed,
  mailbox-protected state machines with **source-generated typed facades**: public async methods are the
  message surface, a generated `I{Name}` facade enqueues each call as a statically-typed work item (no
  reflection, no message envelopes, AOT-clean), and `IActorSystem.Get<IOrderFulfillment>(orderId)` addresses
  the virtual activation (created on first message, passivated after an idle timeout, per-activation DI
  scope; optional `IActorLifecycle` load/flush hooks). Execution is Orleans-style single-threaded:
  non-reentrant by default, with class-level `[Reentrant]` opting into turn-based interleaving (turns
  interleave at awaits, never run in parallel — encoded in a dedicated test suite); every call carries a
  timeout backstop (default 30 s) so actor→actor call cycles fail diagnosably instead of hanging. Exceptions
  cross the mailbox unwrapped with their actor-side stack traces; `Elarion.Actors` ActivitySource/Meter spans
  make a call look like an RPC hop. Actors are module-scoped like handlers (`AddActors` hook in
  `ConfigureDefaultServices`; `[assembly: GenerateActors]`/`[UseElarion]`; diagnostics `ELACT001`–`ELACT007`,
  including an analyzer flagging `ConfigureAwait(false)` inside `[Reentrant]` actors and a guard steering
  event consumption to relay consumers that call the facade)
  and deliberately **single-node** — clustering is a non-goal (swap to Orleans/Akka.NET/Proto.Actor per the
  ADR-0025 seam philosophy). The call path is benchmarked (`tests/Elarion.Benchmarks`, BenchmarkDotNet) and
  optimized step-by-step (pooled per-call cancellation, sync-enqueue fast path, pass-through facades:
  ~448 B / ~1.8M msg/s per mailbox pipelined). See [ADR-0042](docs/decisions/0042-in-memory-actors.md) and
  the [Actors concept doc](docs/concepts/actors.mdx).
- **File payloads — the in-memory `ElarionFile` tier and the staged-blob tier (ADR-0039).** A handler declares
  "I receive/return a file" once and every transport carries it the way that suits it best. **`ElarionFile`**
  (in `Elarion.Abstractions`, next to `Result<T>`) is the **small-file tier** — deliberately bytes-only
  (content + content type + optional file name, rule of thumb ≲ 4 MB). A `Result<ElarionFile>` response is
  served as a streamed file download over HTTP (`ElarionHttpResults.ToFileResult`; `application/octet-stream`
  with `type: string, format: binary` in the OpenAPI document via an inert endpoint marker), and rides a fixed
  base64 JSON envelope (`{ contentType, fileName?, data }`, `ElarionFileJsonConverter`, seeded into
  `ElarionFrameworkJsonContext` so it resolves under the AOT-strict serializer with no app registration) over
  JSON-RPC/MCP — **both directions**, so an `ElarionFile` request property is an upload. The exported schema
  marks the envelope `x-elarion-file`, and the TypeScript client generator maps it to a **native `File`**
  (params accept a `File` validated with `z.instanceof(File)`, results materialize one; base64 conversion at the
  call boundary, file-free schemas byte-identical). For **large files**, the staged-blob tier: uploads land in
  the pending area (`MapElarionResumableBlobUploads`/`MapElarionBlobUploads`) and the handler receives a blob reference to stream
  from; exports write a pending owner-scoped blob and return its `BlobRef`, streamed down from the new
  **`MapElarionBlobDownloads`** (`GET {prefix}/{blobId}`, exact-owner fail-closed → 404) — never-committed blobs
  expire via GC, giving temp-file semantics for free. `IFormFile` remains the HTTP-multipart escape hatch. See
  [ADR-0039](docs/decisions/0039-binary-file-responses.md).
- **Host-declared module endpoint hooks — `[ModuleEndpoints]` (ADR-0040).** A module whose assembly is
  deliberately web-free (no shared-framework reference) cannot declare the `MapEndpoints`/`ConfigureEndpointGroup`
  hooks itself, since both take `IEndpointRouteBuilder`. **`[ModuleEndpoints("Name")]`** (in `Elarion.AspNetCore`)
  marks a static class that declares those same hooks *on behalf of* a module — typically in the host, or a web
  companion assembly discovered via the per-assembly Elarion manifest. `AppModuleDiscoveryGenerator` calls them
  inside the named module's feature gate in `MapElarionEndpoints`, composed with the module's own hooks (module
  first, contributors in stable type-name order, group hooks chained), so a disabled module's contributed
  endpoints disappear with it — no hand-duplicated `IsModuleEnabled` check. An unknown module name warns
  `ELMOD004` (hooks skipped); a class with no recognized hook warns `ELMOD005`. See
  [ADR-0040](docs/decisions/0040-host-declared-module-endpoints.md).
- **Client-assigned entity identity (ADR-0038).** Elarion's stance is now enforced end to end: the
  application owns entity identity, mints ids in code with `Guid.CreateVersion7()` (UUIDv7 — time-ordered,
  index-friendly), and the model says so. The `[GenerateDbSets]` `ConfigureEntities` now ends with a
  generated **client-assigned Guid key pass** that declares the discovered domain entities'
  single-property `Guid` primary keys `ValueGeneratedNever` — scoped to the discovered entities'
  *assemblies*, so navigation-discovered children (where EF's insert-vs-update heuristic misreads a set id
  on a "generated" key and a replace-children update dies with `DbUpdateConcurrencyException` on a real
  database, dotnet/efcore#35090) are covered while Identity/framework entities keep their packaged
  generation; explicit or data-annotation configuration, custom value generators, and store defaults always
  win. Schema-neutral: adopting it produces one *empty* migration to re-sync the snapshot. Minting a Guid
  id with `Guid.CreateVersion7()` (UUIDv7) is the documented convention (framework code and docs updated
  to match); the model pass prevents the phantom UPDATE regardless of v4 vs v7.
  `ApplyElarionIdentity` now declares `ValueGeneratedOnAdd` explicitly for a `Guid` `TKey`, so no app-level
  key convention can reinterpret Identity's keys. A Testcontainers pin test proves the replace-children
  pattern both ways (the EF InMemory provider skips the affected-rows check and cannot catch it). See
  [ADR-0038](docs/decisions/0038-client-assigned-entity-identity.md) and
  [Entity identity](docs/capabilities/entity-framework.mdx).
- **Protocol-neutral staged (resumable) uploads + Azure Blob Storage backend (ADR-0035).** The tus staging seam
  is promoted into `Elarion.Blobs` as **`IStagedUploadStore`** — offset-guarded `AppendAsync`, an **explicit,
  idempotent `CompleteAsync`** that seals the staged bytes into a pending blob, nullable declared length
  (deferred-length uploads), and all expiry policy arriving as data (`StagedUploadCreation.ExpiresAt`,
  `StagedUploadCompletion.SessionExpiresAt`/`BlobExpiresAt`). This is the shape of the IETF *Resumable Uploads*
  draft ("tus 2.0"): when it stabilizes it becomes a second endpoint adapter over the same seam, and every
  staging backend lights up unchanged. `Elarion.Blobs.Tus` is now a **pure protocol adapter** (policy in
  `ResumableBlobUploadOptions`, including the new `CompletedSessionRetention`), completes uploads explicitly (no more
  zero-byte-append finalize hack), and **self-heals** the append-versus-completion crash window on the next
  `HEAD`. The provider-neutral collectors (`StagedUploadGarbageCollector`, and `BlobGarbageCollector`, moved up
  from `Elarion.Blobs.PostgreSql`) live beside the seam, so the in-memory staging default is now swept too.
  New **`Elarion.Blobs.Azure`** exercises the seam on the bare Azure SDK: `AzureBlobStore` implements
  `IBlobStore` + `IBlobLifecycle` over blob metadata (ETag-guarded commit/GC races), and
  `AzureStagedUploadStore` stages each session as an **append blob** whose offset guard is the server-side
  `If-Append-Position-Equal` precondition, completing via a **server-side copy** into the final pending blob —
  no relational staging table, zero protocol knowledge (`AddElarionAzureBlobStore` /
  `AddElarionAzureBlobLifecycle` / `AddElarionAzureStagedUploads`; Azurite-backed integration tests). See
  [ADR-0035](docs/decisions/0035-protocol-neutral-staged-upload-seam.md).
- **Blob listing — prefix + delimiter virtual hierarchy (ADR-0036).** `IBlobStore` gains
  **`ListAsync(BlobListRequest)`** and **`ListContainersAsync`**: flat prefix listing, optionally rolled up
  into delimiter-inclusive virtual-directory `Prefixes` (the S3/Azure/GCS model — deliberately *not* real
  directories; apps that need folder semantics model folders as entities). Entries page in ordinal name
  order behind an opaque continuation token; `BlobMetadata` now carries the lifecycle **`State`** and the
  request filters on it, so browse surfaces can hide pending uploads. `BlobStoreExtensions.ListAllAsync`
  adds the auto-paging `IAsyncEnumerable` enumeration migration/backup tooling wants. Azure maps natively
  onto `GetBlobsByHierarchy` (state filtering is client-side per page — Azure cannot filter metadata
  server-side); PostgreSQL computes the roll-up in one grouped `COLLATE "C"` keyset query over the
  existing `(container, name)` index. Listing is a browse/ops surface — handlers keep answering
  "which blobs belong to X" from their own tables. See
  [ADR-0036](docs/decisions/0036-blob-listing-virtual-hierarchy.md).

### Changed
- **Breaking (telemetry): all duration metrics are now seconds (OTel semantic conventions).** Every Elarion
  duration histogram (`handler.execution.duration`, `actor.message.duration`/`actor.message.queue_wait`,
  `scheduler.job.run.duration`/`scheduler.job.run.lag`, `scheduler.operation.duration`,
  `messaging.consumer.invocation.duration`, `messaging.delivery.duration`, `handler.cache.operation.duration`,
  `resilience.policy.execution.duration`, and the RPC request duration) now records **seconds** (unit `s`)
  instead of milliseconds, and supplies the semconv-recommended bucket boundaries as instrument advice so
  exporters don't fall back to millisecond-scaled default buckets. The JSON-RPC/MCP duration metric is renamed
  `rpc.server.duration` → **`rpc.server.call.duration`** per the current OTel RPC conventions (the retired
  experimental name was defined in milliseconds). The public `Record*` helpers on the telemetry classes now
  take a `TimeSpan` instead of `double elapsedMilliseconds`. Span attributes with an explicit `_ms` suffix
  (e.g. `scheduler.job.duration_ms`) are unchanged — they are self-describing. Update dashboards and alerts
  accordingly.
- **Breaking (blob storage wiring):** `PostgreSqlBlobStore<T>` no longer depends on an injected
  `NpgsqlDataSource`. Its dedicated streaming-read connection is now **cloned from the blob `DbContext`'s own
  connection** (`ICloneable.Clone()` → the connection's owning data source), so it shares the context's pool,
  type mapping, auth callbacks, and target database by construction — under every EF connection shape
  (`UseNpgsql(connectionString)`, `UseNpgsql(dataSource)`, `AddNpgsqlDataSource` + `UseNpgsql()`). The
  `connectionString` overloads of `AddElarionPostgreSqlBlobStore`, `AddElarionPostgreSqlBlobLifecycle`, and
  `AddElarionPostgreSqlStagedUploads` are **removed**; the context registration is the only connection wiring.
  **Migration:** drop the connection-string argument from those calls; an `NpgsqlDataSource` registered solely
  for the blob store can be deleted (one kept for EF binding is unaffected). See
  [ADR-0041](docs/decisions/0041-blob-streaming-connections-clone-the-context-connection.md).
- **Behavior:** the generated `ConfigureEntities` declares domain `Guid` primary keys `ValueGeneratedNever`
  (ADR-0038, see *Added*). An app that left `Id` unset and relied on EF's client-side Guid generator now
  inserts `Guid.Empty` (failing loudly on the second row): set ids in code (`Guid.CreateVersion7()`,
  recommended) or configure `ValueGeneratedOnAdd()` explicitly on that entity — explicit configuration
  always wins. Add one (empty) migration to re-sync the model snapshot.
- Framework-minted ids are UUIDv7 now (`Guid.CreateVersion7()`): outbox message and correlation ids,
  delivery lease tokens, in-memory event/message ids, scheduler job/run ids, PostgreSQL blob ids,
  staged-upload session ids (PostgreSQL/in-memory/Azure), and the upload endpoints' storage-name segments.
  Ids remain opaque Guids on every contract; only their version bits changed (b-tree-friendly ordering,
  and storage names now list in upload order within an owner prefix).
- **Breaking:** `ITusUploadStore`/`TusUpload`/`TusUploadCreation`/`TusOffsetConflictException` are replaced by
  the `IStagedUploadStore` family in `Elarion.Blobs`; the `Elarion.Blobs.Tus.PostgreSql` package dissolves into
  `Elarion.Blobs.PostgreSql`. **Migration:** `AddElarionTusPostgreSql<T>` → `AddElarionPostgreSqlStagedUploads<T>`,
  `UseElarionTusStorage()` → `UseElarionStagedUploads()`, `[GenerateElarionTusStorage]` →
  `[GenerateElarionStagedUploads]` (diagnostic `ELTUS001` → `ELBLB002`), staging table default `tus_uploads` →
  `staged_uploads` (declared length column is now nullable), and `TusGcOptions` → the provider-neutral
  `StagedUploadGcOptions` with completed-session retention moving to `ResumableBlobUploadOptions.CompletedSessionRetention`.
  The tus wire behavior is unchanged. `Elarion.Blobs` now references the `Microsoft.Extensions.*` abstractions
  packages (DI/Hosting/Logging) to host the seam's default and collectors. The tus adapter's host-facing API
  also drops the protocol name so the resumable-upload protocol is swappable without touching wiring:
  `AddElarionTus` → `AddElarionResumableBlobUploads`, `MapElarionTus` → `MapElarionResumableBlobUploads`,
  `TusOptions` → `ResumableBlobUploadOptions` (the package `Elarion.Blobs.Tus`, its namespace, the internal
  tus protocol helpers, and the wire behavior are unchanged — the tus identity lives in the package, not the
  host-facing verbs).
- **`@swimmesberger/elarion-contributions` — adoption-feedback revisions (ADR-0032 addendum).** Two production
  adoptions ([#71](https://github.com/swimmesberger/Elarion/issues/71) — a Vite SPA with no auth;
  [#72](https://github.com/swimmesberger/Elarion/issues/72) — a TanStack Start SSR app) surfaced framework
  gaps, not user errors. **`when` clauses are now strictly typed** against the vocabulary — a typo'd or
  out-of-vocabulary name is a compile error (the `Name | (string & {})` escape hatch had silently voided that
  guarantee on every axis, and the fail-closed evaluator turned typos into invisibly hidden UI), and
  `Vocabulary` axes are optional so a no-auth app binds `{ module }` only and a stray permission/flag/role
  clause fails to compile. New **`ItemOf`/`ContextOf`** extractors plus a typed `<ExtensionSlot context=…>`
  deliver the point's declared slot context to the render prop (previously phantom, forcing hosts to smuggle
  it through a separate React context). **`createContributionRegistry`** is generic over the vocabulary and
  **throws on two co-visible contributions to one point sharing an id** (ids double as render keys). New
  **`createStaticCapabilities`** ships the no-snapshot `CapabilityReader` (modules/permissions/roles default
  `"all"`, flags none) for self-hosted/no-auth apps. Docs flip the recommended composition to *manifests by
  glob, routes registered statically* (a glob-composed tree degrades `Link` **and**
  `useLoaderData`/`useParams`), and gain a TanStack Start (SSR) shim, a no-auth recipe, and a Vite React-dedupe
  callout. See the [ADR-0032](docs/decisions/0032-frontend-contribution-model.md) addendum and
  [the frontend-modules concept doc](docs/concepts/frontend-modules.mdx).

### Added
- **User-context trace & log enrichment — on by default (ADR-0033).** Every handler span is now enriched with
  the calling user, and a matching `ILogger` scope carries that context onto every log line the handler produces,
  so traces and logs can be filtered by user. The Elarion source generator attaches a new
  **`HandlerContextEnrichmentDecorator`** (`Elarion.Pipeline`) immediately inside the `TracingDecorator`, so it
  tags `Activity.Current` (the handler span) and its `BeginScope` wraps the authorization/validation/handler
  chain — a denied or invalid request is still attributed to its caller. Because it runs in the handler pipeline
  rather than an ASP.NET middleware, it works identically across **every** transport (JSON-RPC, `[HttpEndpoint]`,
  MCP, scheduler jobs, event consumers), reading the dispatch-scope-seeded `ICurrentUser`; anonymous executions
  add nothing. The decorator itself is user-agnostic — it drains whatever the registered **`IHandlerContextEnricher`**
  instances (new seam in `Elarion.Abstractions.Diagnostics`) contribute. The framework ships one,
  **`UserContextEnricher`**, registered by default when current-user support is added (`AddElarionClaimsCurrentUser`),
  emitting `user.id` + `user.roles` + `user.permissions` (OpenTelemetry semantic-convention `user.*` keys, not the
  deprecated `enduser.*`); **email is PII and opt-in**, and user identity is deliberately kept **off metrics**
  (unbounded cardinality) — it rides only the span and the log scope (which surfaces only when the host enables
  `IncludeScopes`). Configure or disable the built-in enricher with **`AddElarionUserContextEnrichment(o => …)`**;
  contribute your own trace tags / log-scope items — a tenant id, a request source, a correlation value — by
  implementing `IHandlerContextEnricher` and registering it with **`AddElarionHandlerContextEnricher<T>()`**
  (composes with, rather than replaces, the built-in one). Zero new package dependencies. See
  [ADR-0033](docs/decisions/0033-user-context-trace-and-log-enrichment.md) and
  [Telemetry & observability › User & request context](docs/capabilities/telemetry.mdx).
- **Inbox for integration-event consumers — on by default (ADR-0022).** Handler-form consumers of an
  `IIntegrationEvent` are now deduplicated automatically: the handler generator attaches the ADR-0021
  `IdempotencyDecorator` with a synthesized `Consumer`-scoped policy — owner = the consuming handler's identity,
  key = the delivered message id — claimed **inside the consumer's own transaction** (it takes over unit-of-work
  ownership from `TransactionDecorator` there), so a redelivered message replays the committed claim instead of
  re-running the consumer's effect. Lease races use `WaitThenReplay` (only a *committed* claim is ever
  acknowledged); a failed `Result` rolls the claim back and the message retries. Opt out with the new
  **`[AllowDuplicates]`** attribute — the consumer-side mirror of `[AllowAnonymous]`, a positive declaration
  that redelivery is harmless (naturally idempotent effect, or dedup delegated to a message-id-keyed
  downstream), restoring the plain transaction decorator (`ELINBX001` when declared off-plane). Claims expire
  after a fixed 24 h, well above the outbox retry window. Attachment is **soft**: with no
  `IIdempotencyStore` registered the consumer runs un-deduped as before; `AddElarionOutbox<T>` and the in-memory
  integration bus now wire `AddElarionIdempotency()` so the store is present by default (pair the outbox with
  `AddElarionIdempotencyEntityFrameworkCore` for claims that survive restarts — inbox rows share the idempotency
  table under a `"consumer"` scope). New **`IEventContext.MessageId`** (`Guid?`, `null` on the domain plane)
  exposes the durable, redelivery-stable message identity — use it (not `CorrelationId`, a tracing id) for
  hand-rolled dedup and as the idempotency key for downstream systems; both delivery tiers also seed it into the
  scope's `IIdempotencyKeyAccessor`. Domain-event and method-form consumers are never inboxed. See
  [ADR-0022](docs/decisions/0022-inbox-idempotent-event-consumers.md) and
  [Handling duplicates](docs/capabilities/events/consuming-events.mdx).
- **Client capability bootstrap (`Elarion.Session`, ADR-0030).** A framework-shipped handler returns one snapshot
  of what the backend offers the current user and deployment — enabled modules, the exposed flags/variants, and
  the user's roles/permissions — so a frontend can hide/adapt UI from a single call (a **read-only UX projection,
  not enforcement**; the handler's `[RequirePermission]`/`[FeatureGate]` is still the real gate). Modules opt in
  by enumeration with **`[ClientFeatures("a","b")]`** (`Elarion.Abstractions.Modules`) on their `[AppModule]`
  type — leak-safe, module-gated — which `AppModuleDiscoveryGenerator` round-trips cross-assembly through the
  Elarion manifest into a gated `configuration.GetClientCapabilityManifest()` (emitted only when a module opts
  in). `SessionHandler` composes the manifest with `IFeatureFlagService`/`IFeatureVariantService`/`ICurrentUser`
  into `SessionResponse { user, modules, flags, variants }` (flag/variant services optional). Wired with
  `AddElarionSession(manifest)` (DI), the bus `MapElarionSession()`, and the concrete REST `MapElarionSession(route)`
  in `Elarion.AspNetCore`; the TypeScript generator emits a self-contained `session-client.ts` with an
  **OpenFeature web-SDK provider** hydrated from one snapshot when the schema exposes `elarion.session`. See
  [ADR-0030](docs/decisions/0030-client-capability-bootstrap.md) and
  [the client-capabilities concept doc](docs/concepts/client-capabilities.mdx).
- **Typed capability vocabulary in the exported schema (ADR-0032).** `JsonRpcSchemaExporter.Generate` accepts an
  optional `JsonRpcSchemaExportOptions` and emits a `capabilities` block — enabled modules with their
  `[ClientFeatures]` names, the structured permission catalog (`{permission,resource,verb}`), and role names —
  auto-resolved by the schema-generation tool from the app's own DI registrations (`ClientCapabilityManifest`,
  now in `Elarion.Abstractions.Modules` beside `[ClientFeatures]`, and `IPermissionCatalog`; both optional, the
  block is omitted when absent so existing schemas stay byte-identical). The TypeScript generator turns the block
  into typed constants and literal unions in `session-client.ts` (`Modules`/`Flags`/`Permissions`/`Roles` with
  `ModuleName`/`FlagName`/`PermissionName`/`RoleName`; accessors take `Name | (string & {})`, falling back to
  `string` on older schemas) — the frontend analog of the generated `ElarionPermissions`, so capability checks
  are compile-checked against the same vocabulary the backend enforces. ADR-0032 also records the frontend
  contribution model (declarative manifests, extension-point tokens, `when` clauses) ahead of its sample-first
  implementation. See [ADR-0032](docs/decisions/0032-frontend-contribution-model.md).
- **Frontend contribution model — `@swimmesberger/elarion-contributions` (ADR-0032, sample-first).** The
  backend's review-isolation rule ("a module only touches its own code") extended to the TypeScript frontend:
  typed extension-point tokens (`defineExtensionPoint` — the frontend `[ModuleContract]`), declarative module
  manifests (`defineModule` + `contribute`; a manifest-level `when` ANDs into every contribution), the
  fail-closed AND `when` evaluator over the capability snapshot (a **read-only UX projection, never security**),
  and the deterministic `createContributionRegistry`. Framework-free, dependency-free core with a `/react`
  sub-export (`ContributionProvider`/`useContributions`/`<ExtensionSlot>`) and a `/tanstack-router` sub-export
  (one `redirectUnless` route guard sharing the `when` semantics) — React and the router are optional peers.
  Point payload shapes, the app shell, module discovery, and route composition stay app-owned (no UI kit, no
  router machinery — non-goals). The Billing web sample is restructured into `platform/` + `modules/*` with
  `import.meta.glob` discovery (a new module is a new folder), proving an app-owned sidebar point and a
  module-owned cross-module row-action point. See
  [the frontend-modules concept doc](docs/concepts/frontend-modules.mdx).
- **Imperative handler transport mapping (ADR-0031).** `HandlerDispatcher.Map<TRequest, TResponse>(name, transports)`
  is documented and reused as the host-facing seam for exposing a handler whose class the host does not own
  (framework-shipped, third-party, or startup-decided) — kept under its existing name. REST stays a concrete,
  hand-authored `MapElarionX(route)` per handler (RDG/AOT-safe; no generic HTTP map, by design). The session
  bootstrap is the first consumer. See [ADR-0031](docs/decisions/0031-imperative-handler-transport-mapping.md).
- **Declarative request validation (`Elarion.Validation`, ADR-0027).** Two-tier validation replaces the
  FluentValidation integration: **tier 1** is standard `System.ComponentModel.DataAnnotations` attributes on the
  request DTO (`[Range]`, `[MinLength]`/`[MaxLength]`/`[Length]`/`[StringLength]`, `[RegularExpression]`,
  `[EmailAddress]`, `[Url]`, `[Base64String]`; requiredness from NRT + `required`, no `[Required]` needed) —
  enforced at runtime **and** exported to every contract surface — while **tier 2** (cross-field, conditional,
  async/DB rules) lives in the handler, returning `AppError.Validation`/`Conflict` inside the transaction. The
  handler generator auto-attaches the framework `ValidationDecorator` (`Elarion.Abstractions.Pipeline`, just
  inside the feature gate, pre-transaction) for any handler whose request graph carries validation attributes —
  zero cost when unannotated — over the new `IRequestValidator` seam (`Elarion.Abstractions.Validation`,
  field-path-keyed `RequestValidationErrors`). The opt-in **`Elarion.Validation`** package (ADR-0017 shape)
  adapts `Microsoft.Extensions.Validation`'s runtime base (never its generator) via `AddElarionValidation()`;
  a new `ValidationResolverGenerator` emits per-module resolvers with constant-constructed attribute arrays
  (no runtime attribute reflection), gated by module enablement. Custom constraints subclass a mapped attribute
  (`[Slug] : RegularExpressionAttribute`) and get enforcement plus every schema for free. New diagnostics
  `ELVAL001` (response cannot represent failure) and `ELVAL002` (attributes present but `Elarion.Validation`
  not referenced — documented but unenforced). See [ADR-0027](docs/decisions/0027-declarative-request-validation.md)
  and [the validation concept doc](docs/concepts/validation.mdx).
- **Constraint export across every contract surface.** The same DataAnnotations flow into all four surfaces:
  `JsonRpcSchemaExporter` injects the JSON Schema keywords (`[Range]` → `minimum`/`maximum` + exclusive
  variants; length attributes → `minLength`/`maxLength`, `minItems`/`maxItems` on arrays;
  `[RegularExpression]` → `pattern`; `[Url]`/`[Base64String]`/`[EmailAddress]` → `format`); MCP tool input
  schemas share the same builder; OpenAPI gets the set natively from Microsoft (verified reflection-off) plus a
  new `[EmailAddress]` → `format: "email"` parity transformer in `Elarion.AspNetCore.OpenApi`; and the
  TypeScript client generator's Zod emitter maps the keywords (`.min`/`.max`, `.regex`, `.gte`/`.lte`,
  `.gt`/`.lt`, array `.min`/`.max`, `.int()`, `.uuid()`/`.email()`/`.url()`). The generated client emits
  **params schemas** (`rpcParamsSchemas`) beside result schemas and **pre-validates request params by default**
  (`validateParams: false` opts out; a local failure throws `RpcParamsValidationError`, batch items included;
  Zod v3 and v4 compatible) — a tier-1 violation never costs a round trip, and what the client pre-validates is
  by construction what the server enforces.
- **OpenAPI for the HTTP transport (`Elarion.AspNetCore.OpenApi`).** An opt-in sibling over
  `Microsoft.AspNetCore.OpenApi` that brings the `[HttpEndpoint]` REST transport to schema/contract parity with
  JSON-RPC (ADR-0026). `AddElarionOpenApi()` + `app.MapOpenApi()` serve a standard OpenAPI document; Elarion adds
  the wiring Microsoft can't: canonical-JSON schema generation (reflection-off), the module tags the generator
  now emits (`.WithTags`), normalized operation ids, and the idempotency contract for `[Idempotent]` handlers
  (an `Idempotency-Key` header parameter + an `x-elarion-idempotent` vendor extension, the OpenAPI analog of the
  JSON-RPC `idempotent` flag). Client generation is off-the-shelf (`openapi-typescript` + `openapi-fetch`, or
  Kiota) and build-time export reuses `Microsoft.Extensions.ApiDescription.Server` — no bespoke generator and no
  Elarion OpenAPI MSBuild package. Pins `Microsoft.OpenApi` ≥ 2.7.5 (advisory GHSA-v5pm-xwqc-g5wc). See
  [`docs/capabilities/transports/openapi`](docs/capabilities/transports/openapi.mdx).
- **`AddElarionHttpJson()`.** Base HTTP-transport wiring in `Elarion.AspNetCore` that aligns ASP.NET's
  `Microsoft.AspNetCore.Http.Json` options with the canonical `IElarionJsonSerialization` configuration, so the
  `[HttpEndpoint]` transport (de)serializes request bodies and responses through the source-generated contexts
  with reflection off — closing a latent gap where a `[HttpEndpoint]` JSON body could not deserialize under the
  AOT-strict default. Idempotent, a deliberate global alignment, and overridable by a later
  `ConfigureHttpJsonOptions`; `AddElarionOpenApi()` calls it.
- **Host-priority JSON resolver overrides.** `ElarionJsonOptions.OverrideTypeInfoResolvers` composes ahead of
  every `TypeInfoResolvers` entry, so a host can override how any type serializes — including envelope types a
  transport context registers first-match (previously unbeatable). The full chain is overrides → contributed
  resolvers → the framework context → the optional reflection fallback.
- **Blob upload lifecycle + resumable (tus) transports.** A "pre-upload then reference, reclaim if
  abandoned" model for attaching files to an entity over a JSON transport that cannot carry binary.
  `Elarion.Blobs` gains the provider-neutral, S3-free lifecycle: `BlobLifecycleState` (`Pending`/`Committed`),
  the optional `IBlobLifecycle` capability (`CommitAsync` promotes a pending blob **atomically with the caller's
  entity insert**; `DeleteExpiredPendingAsync` is the garbage-collection entry point), and additive
  `BlobUploadRequest.InitialState`/`ExpiresAt` (defaults keep a plain `SaveAsync` permanent).
  `Elarion.Blobs.PostgreSql` implements it with `state`/`expires_at` columns behind a partial index over pending
  rows, a set-based delete that never races a concurrent commit, and the lease-free `BlobGarbageCollector` sweeper
  (`AddPostgreSqlBlobLifecycle`). Two open HTTP transports produce pending blobs over the neutral `IBlobStore`:
  `Elarion.Blobs.Tus` implements **tus 1.0** (Creation/Core/Expiration/Termination) — the open, resumable,
  large-file, browser-close-resilient protocol supported natively by Uppy (`@uppy/tus`) and `tus-js-client`,
  returning the reference in the `Elarion-Blob-Ref` header — with durable PostgreSQL staging in
  `Elarion.Blobs.Tus.PostgreSql` so in-progress uploads survive restarts; and `Elarion.Blobs.AspNetCore` adds a
  minimal direct-upload endpoint (`MapElarionBlobUploads`) for FilePond and plain `fetch`/`<form>` clients. The S3
  wire protocol (SigV4/`aws-chunked`/XML) is a deliberate non-goal. See
  [`docs/capabilities/blob-uploads`](docs/capabilities/blob-uploads.mdx).
- **Idempotency (`[Idempotent]`).** A transport-neutral, declarative way to make a command handler safe to
  retry: a generated decorator owns a unit-of-work transaction, writes the idempotency key **atomically with
  the handler's business writes**, lets a database unique constraint reject duplicates, and replays the stored
  `Result<T>`. Single-transaction and success-only by default (a failure rolls back → the key stays retryable;
  opt-in `StoreFailures = Definitive` stores definitive failures via a savepoint); a concurrent in-flight
  duplicate fast-fails with `409` (Postgres `lock_timeout`, configurable `WaitThenReplay`); reuse with a
  different body is `422`; missing key is `400`. Concurrent duplicates serialize across nodes on the database
  unique constraint — **no external distributed lock**. The `[Idempotent]` attribute, the
  `IIdempotencyStore`/`IIdempotencyKeyAccessor`/`IUnitOfWork` seams, the `IdempotencyDecorator`, and a
  framework-owned `TransactionDecorator` live in `Elarion.Abstractions`; the in-memory default store and
  `AddElarionIdempotency` in `Elarion`; the durable EF Core store, `[GenerateElarionIdempotencyKeys]`
  generator, and retention purge in the new **`Elarion.Idempotency.EntityFrameworkCore`**; the EF unit of work
  in the new **`Elarion.EntityFrameworkCore.UnitOfWork`**; and the `Idempotency-Key` HTTP header capture
  (`UseElarionIdempotencyKey`) in `Elarion.AspNetCore`. New diagnostics `ELIDEM001`–`ELIDEM004` and
  `ELIDEMEF001`. See [ADR-0021](docs/decisions/0021-idempotency.md) and
  [the idempotency concept doc](docs/concepts/idempotency.mdx).
- **Idempotency across the wire.** The JSON-RPC schema export now marks each `[Idempotent]` operation with
  `"idempotent": true`, the server reads a per-call key at `params._meta` (batch-correct, JSON-RPC and MCP), and
  the generated TypeScript client **attaches an idempotency key by default** (a `crypto.randomUUID()` at
  `params._meta`) to those operations — configurable via `idempotency` on the client and a per-call
  `idempotencyKey` override. Retry stays a higher-layer concern (e.g. TanStack Query); the client only attaches
  the key.
- **Canonical JSON serialization (`IElarionJsonSerialization`).** One framework-owned `JsonSerializerOptions`
  that every subsystem reads — JSON-RPC, MCP, idempotency, caching, the outbox, and settings — so a host
  configures the JSON type context once instead of threading options into each subsystem. `ElarionJsonOptions`
  (naming knobs, an ordered resolver list, `EnableReflectionFallback`, `PostConfigure`) and the
  `IElarionJsonSerialization` accessor live in `Elarion.Abstractions.Serialization`; `AddElarionJson` /
  `ConfigureElarionJson` register and compose it over a plain contributor seam (no `Microsoft.Extensions.Options`
  dependency). The generated `AddElarion(configuration)` contributes every enabled module's source-generated
  context automatically. **AOT-strict by default:** a type missing from every source-gen context throws instead
  of silently reflecting; reflection is opt-in via `EnableReflectionFallback`. No bare `JsonSerializerOptions`
  is registered in DI, so Elarion never collides with a host's own registration. See
  [ADR-0023](docs/decisions/0023-canonical-json-serialization.md).
- **Cross-instance scheduler coordination (recurring jobs run once per cluster).** The in-memory scheduler was
  the last stateful subsystem without a durable rung: on N nodes every recurring job fired N times. A node now
  claims each recurring occurrence in a shared database row right before executing it, and exactly one node wins
  — the others record a `claimed-elsewhere` skip and continue. Cron occurrences claim their exact wall-clock slot
  (`INSERT … ON CONFLICT DO NOTHING`; the composite PK is the fence); fixed-rate/fixed-delay occurrences — whose
  due times are node-anchored — dedupe by a one-interval window serialized with a per-job `pg_advisory_xact_lock`;
  one-time startup schedules stay per-node. The transport-neutral `IScheduledOccurrenceCoordinator` seam and the
  always-claims `LocalScheduledOccurrenceCoordinator` default live in `Elarion.Abstractions`/`Elarion` (single-node
  behavior is unchanged, no I/O); the new **`Elarion.Scheduling.EntityFrameworkCore`** ships the claims table
  (`UseElarionSchedulerClaims` / `[GenerateElarionSchedulerClaims]` with a bundled generator, `ELSCH001`), the
  `EfCoreScheduledOccurrenceCoordinator`, and a retention purge worker
  (`AddElarionSchedulerEntityFrameworkCore<TDbContext>`). Coordination fails **closed** (an unreachable claims
  database skips the occurrence rather than duplicating it); recurring occurrences are at-most-once. Durable
  runtime one-shot jobs remain the planned phase 2. `[ScheduledJob(Placement = JobPlacement.EveryNode)]` opts a
  recurring job out of coordination for jobs that maintain process-local in-memory state (which coordination would
  leave stale on the losing nodes). See [ADR-0025](docs/decisions/0025-distributed-scheduler-coordination.md) and
  [`docs/capabilities/scheduling/multi-node`](docs/capabilities/scheduling/multi-node.mdx).
- **Cross-instance settings change notification over PostgreSQL `LISTEN/NOTIFY`.** The EF Core settings store
  composed with the in-process change source was single-instance: a settings write on one node never reached
  another node's `IChangeToken` watchers (or the scheduler's `${…}` live rescheduling) until it restarted. The
  new opt-in **`Elarion.Settings.PostgreSql`** (`AddElarionPostgreSqlSettingsChanges(connectionString | NpgsqlDataSource)`)
  implements the existing `ISettingsChangeSource`/`ISettingsChangePublisher` seams over `LISTEN/NOTIFY`: a hosted
  listener per node fires watch tokens on every node in commit order (and fires all watches after a reconnect,
  since PostgreSQL does not queue for absent listeners). A new `IEfCoreSettingsChangeNotifier` seam lets the store
  announce writes on its own connection, so a write inside a caller-owned transaction is delivered only on commit
  and never on rollback. See [ADR-0024](docs/decisions/0024-postgres-listen-notify-settings-changes.md).
- **Streaming PostgreSQL blob reads.** `PostgreSqlBlobStore.OpenReadAsync` no longer buffers the whole blob into
  memory: it opens a dedicated connection from an injected `NpgsqlDataSource` and reads via
  `CommandBehavior.SequentialAccess` + `NpgsqlDataReader.GetStream`, with the reader/command/connection owned by
  the returned `BlobDownload` (released on disposal, double-dispose safe). A read inside a caller-owned ambient
  transaction stays buffered so it sees the caller's own uncommitted writes. See
  [`docs/capabilities/blob-storage`](docs/capabilities/blob-storage.mdx).
- **EF wiring parity across every EF-backed subsystem.** Each now offers the same three affordances: a model-wiring
  method with `tableName`/`schema` overrides and a `snakeCase` toggle, a `[GenerateElarionX]` bundled-generator
  trigger, and case-aware defaults. New bundled generators for the outbox (`[GenerateElarionOutbox]`, `ELOBX001`),
  settings (`[GenerateElarionSettings]`, `ELSET001`), PostgreSQL blob storage (`[GenerateElarionBlobStorage]`,
  `ELBLB001`), and tus staging (`[GenerateElarionTusStorage]`, `ELTUS001`); the existing idempotency-keys,
  resource-grants, and Identity generators gain `TableName`/`Schema` (and Identity `Schema`/`TablePrefix`) knobs.
  The PostgreSQL blob and tus stores now build their raw SQL from the EF model, so the overrides apply to the
  Npgsql content path too.

### Changed
- **Abstractions holds contracts, not implementations — pipeline decorators moved to core (ADR-0034).** The nine
  framework pipeline decorators (`TracingDecorator`, `AuthorizationDecorator`, `ValidationDecorator`,
  `FeatureGateDecorator`, `IdempotencyDecorator`, `ResilienceDecorator`, `CacheDecorator`,
  `CacheInvalidationDecorator`, `TransactionDecorator`) and `HandlerTelemetry` moved out of `Elarion.Abstractions`
  into `Elarion` core — the decorators under the new **`Elarion.Pipeline`** namespace, `HandlerTelemetry` under
  **`Elarion.Diagnostics`**. `Elarion.Abstractions` now holds only contracts (interfaces, attributes, records) and
  grants `InternalsVisibleTo("Elarion")` as the reference implementation. The source generator emits the new
  fully-qualified names; the emitted pipeline order is unchanged and no package gains a new dependency.
  **Breaking (namespace):** code referencing these types directly updates its `using`s — most notably a host's
  OpenTelemetry registration of `HandlerTelemetry.ActivitySourceName`/`MeterName` now imports `Elarion.Diagnostics`.
  See [ADR-0034](docs/decisions/0034-abstractions-holds-contracts-not-implementations.md).
- **Validation errors are field-keyed end to end.** `ValidationErrorData` gains an optional
  `FieldErrors: IReadOnlyDictionary<string, string[]>?` beside the existing flat `Errors` list (additive), and
  `AppError.Validation` gains a field-keyed factory overload. Keys are **wire-named field paths** per the
  canonical JSON naming policy (`"address.street"`, indexers preserved: `"deliveries[1].street"`; the empty key
  is not field-specific). HTTP 400s now surface `FieldErrors` as the standard RFC 7807 `errors` extension (the
  `HttpValidationProblemDetails` shape); JSON-RPC carries the payload in `error.data` — so a client-side Zod
  pre-flight failure and a server 400 address the same field the same way. The TypeScript generator now emits
  params schemas alongside result schemas and the generated client validates params by default (set
  `validateParams: false` to keep the previous behavior).
- **`[HttpEndpoint]` responses serialize through the aligned HTTP JSON options.** `ElarionHttpResults.ToResult`
  now returns `TypedResults.Ok` instead of a custom result type, so request binding, responses, and OpenAPI
  schemas all flow through one `Microsoft.AspNetCore.Http.Json` options object (a host override applies
  consistently to both directions). Consequence: a `[HttpEndpoint]` host must call `AddElarionHttpJson()` (or
  `AddElarionOpenApi()`) so responses serialize under the reflection-off default; by default REST output still
  matches the JSON-RPC/MCP transports for the same DTO.
- **DI registration verbs unified to `AddElarionX`, and blob/tus storage wiring renamed (breaking).**
  `AddInMemoryScheduler` → `AddElarionScheduler`, `AddInMemoryDomainEventBus` → `AddElarionDomainEventBus`,
  `AddInMemoryEventBus` → `AddElarionInMemoryEventBus`, `AddInMemoryIntegrationEventBus` →
  `AddElarionInMemoryIntegrationEventBus`, `AddPostgreSqlBlobStore`/`AddPostgreSqlBlobLifecycle` →
  `AddElarionPostgreSqlBlobStore`/`AddElarionPostgreSqlBlobLifecycle`, `AddMicrosoftResilienceRuntime` →
  `AddElarionResilience`, and the blob model-wiring `UsePostgreSqlBlobStorage` → `UseElarionBlobStorage`.
  **Migration:** rename the calls. The PostgreSQL blob/tus registration methods now require connection info
  (a connection string overload, or an `NpgsqlDataSource` in DI) for streaming reads. `EfCoreSettingsStore`
  takes an `IEfCoreSettingsChangeNotifier` instead of an `ISettingsChangePublisher` + logger;
  `PostgreSqlBlobStore` takes an `NpgsqlDataSource`; `ApplyElarionIdentity`'s signature is now
  `(schema, tablePrefix, snakeCase)`; the PascalCase default resource-grants table is `ElarionResourceGrants`
  (was `ResourceGrants`); and the idempotency/grants index names derive from the table name.
- **Soundness-hardening pass: breaking contract and schema changes (breaking).** A full adversarial audit of the
  framework's concurrency, transaction, authorization, and AOT paths was fixed in one pass; the correctness fixes
  below ride on these breaks. **Migrations:** the idempotency key table gains a leading `operation` PK column
  (`(operation, scope, owner, key)`); `stored_blobs` gains an `owner_id` column and the `tus_uploads` staging
  index changes shape — regenerate migrations for all three. `IOutboxStore.MarkProcessedAsync`/`MarkFailedAsync`
  now take the claimant's `lockId` and return `bool`, and `MarkPermanentlyFailedAsync` parks poison messages.
  `StoredResult<T>` is replaced by a non-generic `StoredResult` (value carried as pre-serialized JSON) so
  `[Idempotent]` round-trips AOT-strict. Resource grants are keyed by `Type.FullName` (was `Type.Name`) — re-key
  existing grant rows or set an explicit `ResourceTypeName` on all three paths. `[CacheInvalidate]` defaults to
  `Scope = Global` (was `CurrentUser` — the old default let an admin's mutation strand another user's cached
  read). Keyset cursors carry a keyset-identity tag (format v2): previously-issued cursors are rejected loudly,
  and a malformed cursor now throws `MalformedCursorException` instead of silently returning page 1.
  `ITusUploadStore.AppendAsync` drops its unused chunk-length parameter. An unseeded `ICurrentUser` is now
  anonymous (`IsAuthenticated == false`) instead of throwing, so deny-by-default fails closed off-transport.
  Nested `IUnitOfWork.BeginAsync` joins the ambient transaction via a savepoint (command-calling-command via
  `IHandlerSender` no longer throws), and `CommitAsync` flushes pending `DbContext` changes before committing.
- **JSON serialization is configured centrally, not per subsystem (breaking).** `AddElarionJsonRpc` and
  `AddElarionMcp` no longer take a `JsonSerializerOptions` parameter, and `JsonRpcOptions.SerializerOptions` is
  removed — both read the canonical `IElarionJsonSerialization`. `ISettingsManager` typed access is now
  ergonomic-only (`GetAsync<T>(key, fallback)` / `SetAsync<T>(key, value)`, resolving type info from the
  accessor) instead of taking an explicit `JsonTypeInfo<T>`. `OutboxOptions.SerializerOptions` is now nullable
  and defaults to the canonical options (its reflection-based default is removed). **Migration:** delete any
  hand-built `JsonSerializerOptions` and its `AddSingleton`; call `AddElarion(configuration)` (which contributes
  module contexts) and, if needed, `ConfigureElarionJson(o => …)` for custom naming/resolvers; drop the options
  argument from `AddElarionJsonRpc`/`AddElarionMcp`.
- **The module bootstrapper is auto-generated as the fixed-name `ElarionBootstrapper` (breaking).**
  `[GenerateModuleBootstrapper]` becomes an **assembly** attribute (`[assembly: GenerateModuleBootstrapper]`)
  and `AppModuleDiscoveryGenerator` emits the host wiring (`AddElarion`, `MapElarionEndpoints`,
  `RegisterHandlers`, `GetMcpMetadata`, …) as a framework-named `ElarionBootstrapper` static in the host's root
  namespace — you no longer declare a `partial class`. Framework-owned names give every Elarion host the same
  composition root (see [ADR-0018](docs/decisions/0018-generated-infrastructure-is-framework-named.md)).
  **Migration:** delete your `[GenerateModuleBootstrapper]` partial class, add
  `[assembly: GenerateModuleBootstrapper]`, and reference `ElarionBootstrapper.RegisterHandlers` (etc.) instead of
  your old type name.
- **Split the web-free Identity model into `Elarion.EntityFrameworkCore.Identity` (breaking).** The
  `[GenerateElarionIdentity]` marker, its bundled source generator, and the `ApplyElarionIdentity` model
  helper moved out of `Elarion.AspNetCore.Identity` into a new `Elarion.EntityFrameworkCore.Identity` package
  that depends only on EF Core + `Microsoft.AspNetCore.Identity.EntityFrameworkCore` (no
  `Microsoft.AspNetCore.App` `FrameworkReference`). A persistence/application layer that owns the `DbContext`
  can now compose the snake_case Identity model **without** pulling in the ASP.NET shared framework — the same
  EF-only ↔ web split as `Elarion.EntityFrameworkCore` ↔ `Elarion.AspNetCore`. The host wiring
  (`AddElarionIdentity`, the `ICurrentUser` mapping, the authorizer) stays in `Elarion.AspNetCore.Identity`.
  **Migration:** reference `Elarion.EntityFrameworkCore.Identity` from the project that declares
  `[GenerateElarionIdentity]` / calls `ApplyElarionIdentity`, and change its `using Elarion.AspNetCore.Identity;`
  to `using Elarion.EntityFrameworkCore.Identity;`. See [`docs/capabilities/identity`](docs/capabilities/identity.mdx).

### Fixed
- **`Result<Unit>` idempotency payloads no longer touch `GetTypeInfo(typeof(Unit))`.** The generated
  `[Idempotent]`/inbox policy for a `Result<Unit>` response stores only the success flag and reconstructs
  `Unit.Value` on replay — previously the emitted serializer would have thrown on an AOT-strict host, because
  `Unit` is registered in no JSON context.
- **Soundness-hardening pass: ~50 adversarially-verified findings across every subsystem.** Highlights by area —
  *outbox:* finalize is lease-guarded (a stalled worker can no longer wipe a legitimate re-claimant's lease and
  trigger cascading redelivery), failed messages retry with exponential backoff instead of head-of-line blocking,
  and an unresolvable event type is parked loudly instead of silently marked delivered. *Idempotency/transactions:*
  `[Idempotent]` on `Result<T>` handlers no longer throws `NotSupportedException` under the AOT-strict default;
  savepoint rollbacks truncate buffered integration events (consumers never see rolled-back state); the
  `WaitThenReplay` path is bounded by `lock_timeout`; the in-memory store/no-op unit of work warn once that they
  are single-process. *Security:* `[Require*]`/`[FeatureGate]` on a base handler class are honored by the
  generator (a derived handler no longer ships unguarded); grants insert via `ON CONFLICT DO NOTHING` (a duplicate
  grant no longer poisons the ambient transaction); same-named entities in different modules no longer share
  authorization; deny-by-default no longer crashes event consumers. *Generators:* cache keys reject non-scalar
  properties and misspelled `KeyProperties` (new `ELCACHE005–007`, `ELPIPE003`, `ELEFC002`, `ELMOD003`
  diagnostics); `[Resilient]`/`[Cacheable]` are rejected on the event-consumer plane; duplicate `DbSet` names and
  unsupported manifest schema versions are diagnosed; the Identity generator no longer squats the host's
  `OnEntitiesConfigured` seam; `HandlerRegistrationGenerator` and `AppModuleDiscoveryGenerator` discover per node
  (no full-compilation re-bind per keystroke) with strict cache-reuse tests. *Transports:* client disconnects are
  no longer logged as errors or answered into aborted requests; a JSON-RPC batch with an `Idempotency-Key` header
  is rejected instead of replaying item 1's response for item 2; REST responses serialize through the canonical
  JSON options and fail loudly when they're missing; MCP tool exceptions are logged and sanitized. *Runtime:*
  unconditional settings writes no longer drop updates under concurrency; the settings refresher loads before
  other hosted services start; a live variable reschedule no longer injects a concurrent extra run; `[Resilient]`
  jobs without the resilience runtime fail fast at startup; variant resolution is race-free on concurrent first
  calls; the in-memory event pump survives dispatch faults, warns on never-committed events, and domain-event
  re-entrancy is depth-bounded. *Blobs/tus:* `AddElarionTusPostgreSql` wires the pending-blob GC (no more
  leaked pending blobs), finalization is atomic, completed sessions are reaped, ownership checks are exact and
  fail-closed. Every fix carries a regression test (798 tests, Postgres-backed races included).
- **`ICurrentUser` now resolves inside JSON-RPC and MCP handlers (and so does authorization).** The
  dispatchers run each call in a fresh DI child scope, which does not inherit the request scope's scoped
  `CurrentUserSnapshot`, so a handler injecting `ICurrentUser` — or the `AuthorizationDecorator`, which
  reads it — threw `"Current user has not been initialized"`. Now every dispatcher-based transport seeds the
  per-call snapshot the same way: it captures the authenticated principal at its boundary (`HttpContext.User`
  for JSON-RPC, `RequestContext.User` for MCP) into a `DispatchScopeContext`, and one initializer applies it —
  no `IHttpContextAccessor`, no `AsyncLocal`. Plain HTTP endpoints were unaffected. See
  [`docs/capabilities/current-user`](docs/capabilities/current-user.mdx).

### Added
- **Source-generated permission catalog (`ElarionPermissions` + `IPermissionCatalog`), Kubernetes-RBAC style.**
  `[RequirePermission]` now takes a **`(resource, verb)`** pair (`[RequirePermission("properties", Verbs.Read)]`,
  enforced as the composed claim `properties.read`; verb vocabulary open via the new `Verbs` constants or any
  string). A new `PermissionCatalogGenerator` discovers every `[RequirePermission(resource, verb)]`/`[RequireRole]`
  and emits two surfaces, so seeding and role→permission policy enumerate the full set instead of a hand-kept
  `Permissions.All`/`ReadOnly` list — zero central edits per guarded handler. The **compile-time**
  `ElarionPermissions` static (in the assembly's root namespace) exposes `All`/`Roles`/`ByModule`/`ByResource`/
  `ByVerb` and typed accessors (`ElarionPermissions.Properties.Read`), aggregated cross-assembly from the Elarion
  manifest — so static role policy reads like K8s rules (`ByResource["properties"]`, `ByVerb["read"]`). The
  **runtime** `IPermissionCatalog` (`Elarion.Abstractions.Authorization`, registered by `AddElarionAuthorization`)
  exposes the same data for dynamic enumeration, aggregating one `PermissionCatalogModule` per module via the
  module's gated `ConfigureDefaultServices` (cross-assembly; a disabled module contributes nothing). Generation is
  on under `[assembly: UseElarion]` or `[assembly: GeneratePermissionCatalog]`; diagnostics `ELPERM001` (handler
  under no module) and `ELPERM002` (colliding typed accessor). See
  [`docs/concepts/authorization`](docs/concepts/authorization.mdx#permission-catalog).
- **Per-call dispatch-scope seeding (`Elarion.JsonRpc`).** `IDispatchScopeInitializer` +
  `DispatchScopeContext` + the `IServiceProvider.CreateDispatchScope(context)` / `SeedScope(context)` helpers
  carry request-boundary state into the fresh per-call child scope dispatcher-based transports (JSON-RPC, MCP)
  create. Current-user is one registered consumer; hosts add their own (tenant, correlation, …) via
  `TryAddEnumerable`.
- **Off-HTTP `ICurrentUser` (`Elarion` core).** `AddElarionClaimsCurrentUser` + `ClaimsPrincipalCurrentUser` +
  `ClaimsCurrentUserOptions` provide the claims-based `ICurrentUser` with **no ASP.NET dependency**, so gRPC,
  console, or any custom transport gets identity + `[Require*]` authorization by referencing only `Elarion`.
- **`HandlerInvoker.InvokeAsync<TRequest,TResponse>` (`Elarion` core).** The typed-direct transport entry
  point: creates a seeded dispatch scope, resolves the decorated handler, invokes it, and disposes the scope —
  the sibling of the JSON-RPC/MCP name-based dispatch path for transports that know the static handler type.
- **`IAppErrorTranslator<TError>` (`Elarion.Abstractions`).** A seam for mapping `AppError` to a transport's
  wire error type. The JSON-RPC bridge resolves `IAppErrorTranslator<RpcError>` (defaulting to the
  `AppErrorMapper` codes), so a host can override JSON-RPC error codes by registering its own.
- **Runtime-changeable, database-backed settings (`Elarion.Settings` + `Elarion.Settings.EntityFrameworkCore` + `Elarion.Settings.Configuration`).**
  Key/value settings with **swappable abstractions on both sides**. The sink side is `ISettingsStore` plus the
  listen seam `ISettingsChangeSource`/`ISettingsChangePublisher`, keyed by an extensible `(Kind, Owner)`
  `SettingsScope` (`Global` and `User(ownerId)` ship) and hierarchical, virtual `:`-separated keys, with
  optimistic-concurrency `SettingWriteResult`. The shipped in-process backend (single-instance notify) and an
  EF Core backend (`EfCoreSettingsStore<TDbContext>`, change-tracker-free immediate writes, `UseElarionSettings`)
  both implement it. The consuming side is the AOT-clean scoped `ISettingsManager` (typed access via source-gen
  `JsonTypeInfo<T>`, per-user scope resolved from `ICurrentUser`, failing closed when unauthenticated), plus an
  `IConfiguration`/`IOptionsMonitor` adapter (`AddElarionSettingsConfiguration`) with `IChangeToken` reload.
  See [`docs/concepts/settings`](docs/concepts/settings.mdx) and [ADR-0011](docs/decisions/0011-runtime-settings-subsystem.md).
- **Reusable variable substitution (`Elarion.Abstractions.Substitution`).** Spring-style `${key:-default}`
  placeholders resolved from a pluggable `IVariableSource` (and change-observable `IObservableVariableSource`):
  `VariableSubstitution` supports both whole-value and embedded substitution, `ConfigurationVariableSource`
  bridges to `IConfiguration` (and its reload token), and `AddElarionVariableSubstitution` registers a default
  source. A general building block, not tied to any one subsystem. See
  [`docs/concepts/variable-substitution`](docs/concepts/variable-substitution.mdx).
- **Scheduler live reschedule on variable change.** The in-memory scheduler resolves `${...}` schedule
  variables through `IVariableSource`; when the source is observable, a watched-variable change **reschedules
  affected recurring jobs immediately** (signature-based change detection; supersede + re-enqueue; mid-run
  fixed-delay chains reschedule themselves), beyond per-occurrence next-fire pickup.
- **Resource-based & data-level authorization (`Elarion.Abstractions` + `Elarion.Paging` + new `Elarion.Authorization.EntityFrameworkCore`).**
  Per-resource read/write checks **and** efficient database-level filtering, as two opt-in legs driven from one
  declarative source. *List filtering:* `[ResourceFilter<TEntity>]` generates a reflection-free `IQueryAuthorizer<T>`
  predicate composed into `IQueryable` via `.WhereAuthorized(spec, user)` **before** paging — the database filters,
  with correct counts/pagination (never in-memory `@PostFilter`); rules are `OwnerProperty`/`TenantProperty` plus a
  `Shared` rule that becomes a correlated `EXISTS` over the grants table for the caller's user **or any of their
  roles**. *Point check:* `[RequireResource(typeof(T), Operation = "read", Id = nameof(Req.Id))]` extends the
  `AuthorizationDecorator` with an `IResourceAuthorizer` seam — the resource id is a compile-checked request path, not
  an `#id` string ([ADR-0012](docs/decisions/0012-dynamic-variable-references.md)) — and `IResourceAuthorizer` doubles
  as the escape hatch for handler-owned pre-write validation. *Sharing:* the auth-provider-neutral
  `Elarion.Authorization.EntityFrameworkCore` package ships a DB-native `ResourceGrant` table (user/role shares),
  `IResourceGrantStore`, the grants-backed authorizer, and the Identity-consistent `[GenerateElarionResourceGrants]`
  DbSet generator — composes with, but does not depend on, ASP.NET Identity. Generated filter specs are
  auto-registered and module-feature-gated by the host bootstrapper via the assembly manifest. See
  [`docs/concepts/resource-authorization`](docs/concepts/resource-authorization.mdx) and
  [ADR-0013](docs/decisions/0013-resource-and-data-level-authorization.md).

### Changed
- **The event bus is now pub/sub-only; request/reply is unified under typed dispatch (breaking).** See
  [ADR-0010](docs/decisions/0010-event-bus-is-pub-sub-only.md). `IDomainEventBus.RequestAsync` and the single-
  **responder** role of `[ConsumeEvent]` are removed — `[ConsumeEvent]` now means exactly one thing, a fan-out
  subscriber (handler form returns `Result<Unit>`/`IHandler<TEvent>`; method form returns `void`/`Task`/`ValueTask`
  or the non-generic `Result`/`Task<Result>`/`ValueTask<Result>` for a failure channel), and a `Result<T>` *with a
  value* is rejected (`ELEVT005` handler-form, `ELEVT002` method-form; the
  duplicate-responder `ELEVT004` is retired). For an in-process, in-transaction typed request/reply, inject the new
  **`IHandlerSender`** and call `SendAsync<TRequest, TResponse>(request, ct)` (auto-registered by the generated
  bootstrapper, or `AddElarionHandlerSender()` manually), or inject `IHandler<TRequest, Result<TResponse>>` directly. To upgrade a former
  responder: drop `[ConsumeEvent]` and the `IDomainEvent` marker on the request, and replace
  `bus.RequestAsync<R, T>(r, ct)` with `sender.SendAsync<R, T>(r, ct)`.
- **Named handler dispatch is now transport-agnostic (breaking — source + generated host wiring).** A handler
  is mapped onto a single transport-neutral request/reply bus, `HandlerDispatcher`
  (`Elarion.Abstractions.Dispatch`), which owns no serialization or wire format; **JSON-RPC and MCP are now
  thin adapters over that one shared bus** (each serving only the operations flagged for its surface) rather
  than two separate dispatcher instances. `[RpcMethod]` is renamed to **`[Handler]`** and its name is now
  **optional** — when omitted the operation name is inferred by convention as `{module}.{operation}` (the
  handler type name minus a `Handler`/`Command`/`Query`/`Request` suffix, camelCased; an explicit name is
  recommended for stable public/wire contracts). `RpcTransports` is renamed to **`HandlerTransports`**
  (`JsonRpc`/`Mcp`/`All` unchanged) and `[McpMethod]` to **`[McpHandler]`**. The generated host wiring's two
  methods `RegisterRpcMethods`/`RegisterMcpMethods` (and the per-module `Add{Module}JsonRpc`/`Add{Module}Mcp`)
  are replaced by a single **`RegisterHandlers`** (per-module `Add{Module}Handlers`) that both adapters
  resolve, and the JSON-RPC `MapHandler` bridge is removed in favor of mapping onto the `HandlerDispatcher`
  (`dispatcher.Map<Req,Resp>("x")` / `dispatcher.MapDelegate<Req,Resp>("x", fn)`). To upgrade: rename the
  attributes/enum, and change host calls to pass `ModuleBootstrapper.RegisterHandlers` to
  `AddElarionJsonRpc(serializerOptions, …)` and `AddElarionMcp(metadata, serializerOptions, …, configure)`. Pass
  the **same** `RegisterHandlers` delegate to both transports — the shared bus is built once (first registration
  wins). MCP tool calls now dispatch directly through the bus and no longer emit the JSON-RPC transport-level OTel
  span/metric (handler-level tracing is unchanged); operation names must be unique across the bus, and a collision
  is reported at compile time (`ELRPC003`) and rejected at registration.
- **`Elarion` core is now transport-agnostic — it no longer references `Elarion.JsonRpc`.** The
  transport-neutral dispatch-scope rail (`DispatchScopeContext` / `IDispatchScopeInitializer` /
  `CreateDispatchScope` / `SeedScope`) moved to `Elarion.Abstractions` (namespace
  `Elarion.Abstractions.Dispatch`), and the JSON-RPC handler bridge (`MapHandler` / `AppErrorMapper` /
  `JsonRpcAppErrorTranslator`) moved from core into `Elarion.JsonRpc` (which now references
  `Elarion.Abstractions`). JSON-RPC is genuinely package-optional: reference `Elarion.JsonRpc` only when using
  the dispatcher. **Breaking namespaces (pre-1.0):** the rail types are now under `Elarion.Abstractions.Dispatch`;
  `MapHandler` / `AppErrorMapper` are now under `Elarion.JsonRpc`.
- **`ClaimsPrincipalCurrentUser` materializes claims lazily** (on first access, cached) instead of eagerly on
  `Initialize`, so seeding a fresh snapshot per dispatch call costs nothing until a claim is read and no
  claims are parsed twice — making per-call seeding uniform across transports without copying.
- **Identity re-layered into core (breaking for direct users of the ASP.NET types).** The claims snapshot,
  options, and current-user initializer moved from `Elarion.AspNetCore` to `Elarion` core
  (`ClaimsPrincipalCurrentUser` / `ClaimsCurrentUserOptions`); `CurrentUserSnapshot` and
  `AspNetCoreCurrentUserOptions` are removed. `AddElarionCurrentUser` (ASP.NET) now delegates to
  `AddElarionClaimsCurrentUser` and takes `ClaimsCurrentUserOptions`; the middleware seeds the request scope
  via `SeedScope`. Behavior is unchanged for HTTP hosts.
- **Breaking (custom batch strategies):** `IBatchExecutionStrategy.ExecuteAsync` takes a
  `DispatchScopeContext context`; strategies create each per-item scope via
  `CreateDispatchScope(context)` so scoped state (current user, …) is seeded per item.
- The in-memory scheduler now resolves `${...}` schedule variables through the general `IVariableSource` seam
  (config-backed by default via `AddElarionVariableSubstitution`) instead of taking `IConfiguration` directly,
  so the variable source is swappable. `ScheduledJobSchedule.Resolve(IConfiguration)` is unchanged and gains a
  `Resolve(IVariableSource)` overload.

### Removed
- **Breaking:** the FluentValidation integration is removed (pre-1.0, no compatibility shim, ADR-0027):
  `[GenerateModuleValidators]`, `ModuleValidatorRegistrationGenerator` (the per-module `IValidator<T>`
  registration), and every FluentValidation package reference are gone. Imperative rule lambdas were invisible
  to every contract surface — exportable rules hid in unexportable places. **Migration:** move shape constraints
  onto the request DTOs as DataAnnotations (one declaration now feeds runtime enforcement, `rpc-schema.json`,
  OpenAPI, MCP tool schemas, and the Zod client), move business rules into the handler (inside the transaction),
  reference `Elarion.Validation`, and call `services.AddElarionValidation()`. The Billing sample is migrated
  accordingly and drops its hand-written `ValidationDecorator` for the framework one. Teams that want
  FluentValidation can still wire it as an app-owned decorator — which is all it ever was.
- **Breaking:** `ConfigPlaceholder` (`Elarion.Abstractions.Scheduling`) is removed in favor of the general
  `VariableSubstitution`. The common surface — `ScheduledJobSchedule.Resolve(IConfiguration)` — is unchanged;
  only direct callers of the low-level helper need to switch (same `${key:-default}` semantics).

### Documentation
- The validators concept doc is replaced by [`docs/concepts/validation`](docs/concepts/validation.mdx) — the
  two-tier model, the export story, field-keyed errors, and the honest server-only boundary; the tutorial,
  reference tables, and transport docs follow (ADR-0027).
- New [`docs/concepts/transports`](docs/concepts/transports.mdx): authoring a new transport (gRPC, console, …)
  — the seams, the scope rail, off-HTTP `ICurrentUser`, the two invoke paths, and `ErrorKind` mapping.

## [0.2.2] - 2026-06-27

### Added
- **Authorization building blocks (`Elarion.Abstractions.Authorization` + `Elarion` core).** Declarative,
  transport-neutral handler authorization: the `[RequireClaim]`, `[RequirePermission]` (sugar over the
  configured permission claim), `[RequireRole]`, `[RequirePolicy]`, and `[AllowAnonymous]` attributes; an
  async `IAuthorizer` seam with the default `ClaimsAuthorizer` (over `ICurrentUser`, **no ASP.NET dependency**);
  a transport-neutral named-policy seam (`IAuthorizationPolicy`) where `[AuthorizationPolicy("name")]`
  auto-registers a policy per module like `[Service]` (or register manually via `AddElarionAuthorizationPolicy`);
  and an `AuthorizationDecorator` the source generator **auto-attaches** as the outermost functional gate when
  a handler carries a `Require*` attribute. An assembly-/`[AppModule]`-scoped `[ElarionAuthorizationDefaults]`
  flips to secure-by-default (deny unless `[AllowAnonymous]`). `AppError.Unauthorized` (HTTP 401) joins
  `Forbidden` (403), and `ICurrentUser` gains claim access (`HasClaim`/`GetClaimValues`). The same `[Require*]`
  handlers are enforced identically under JSON-RPC, MCP, and HTTP, regardless of the authentication provider.
  See [`docs/concepts/authorization`](docs/concepts/authorization.mdx) and
  [ADR-0009](docs/decisions/0009-authorization-building-blocks.md).
- **`Elarion.AspNetCore.Identity` — optional ASP.NET Core Identity integration.** `AddElarionIdentity<TUser, TRole, TKey, TDbContext>`
  wires Identity + EF stores against a **plain** `DbContext` (no `IdentityDbContext` inheritance). A bundled
  generator, triggered by `[GenerateElarionIdentity<TUser, TRole, TKey>(SnakeCase = true)]` on a `[GenerateDbSets]`
  context, emits the Identity `DbSet`s and a self-contained snake_case-ready model (via the EF generator's new
  neutral `OnEntitiesConfigured` seam) — so the context composes Identity instead of inheriting it. The same
  authorization works with Entra ID / any OIDC-JWT by configuring `AddElarionCurrentUser` claim mapping, no
  Identity package required. See [`docs/capabilities/identity`](docs/capabilities/identity.mdx).
- **`samples/Billing` — a compiled, full-stack, current-pattern sample.** The runnable counterpart of
  the [tutorial](docs/tutorial), rebuilt to the recommended solution structure and full feature set:
  a `Billing.Application` (shared-kernel `Domain` entities under no `[AppModule]`, plus `Core`/`Clients`/
  `Invoicing` modules owning their handlers, validators, services, scheduled jobs, integration events,
  resilience policy, **and** each entity's `IEntityTypeConfiguration<T>`), a `Billing.Infrastructure`
  (PostgreSQL `BillingDbContext` with the EF Core outbox, migrations, and SMTP sender), a `Billing.Api`
  host (JSON-RPC + MCP + scheduler/resilience/cache + OpenTelemetry), a `Billing.AppHost` (**.NET Aspire**
  provisioning PostgreSQL and running the API), and a **Vite + React + Tailwind v4 + shadcn/ui + TanStack
  Query** `web` frontend that calls the API through the **generated** JSON-RPC client. It demonstrates the
  full chain — one C# handler becoming a JSON-RPC method, an exported `rpc-schema.json`, a generated typed
  client, and a React call — and builds as part of the solution.
- **Solution-structure guidance ([`docs/concepts/solution-structure`](docs/concepts/solution-structure.mdx)).**
  Documents the recommended layout for consuming apps: keep entities in a shared-kernel
  namespace (under no `[AppModule]`, so cross-aggregate references never trip the `ELMOD002` boundary
  analyzer), let each module own its `[EntityConfiguration]` `IEntityTypeConfiguration<T>` beside its handlers, keep
  infrastructure to platform capabilities, and graduate to a separate assembly only when multiple hosts
  share the code. The tutorial and the Billing sample follow it.
- **`HandlerMetadata` decorator seam (`Elarion.Abstractions.Pipeline`).** A decorator can declare a
  `HandlerMetadata` constructor parameter; the source generator supplies it with the **concrete handler
  type**, so attribute-driven decorators (e.g. authorization reading a `[RequirePermission]`-style
  attribute) read the handler's attributes correctly **regardless of their position** in the chain.
  This replaces the position-dependent `inner.GetType().GetCustomAttribute(...)` pattern, which fails
  **open** when the decorator is not innermost. See
  [decorator pipelines](docs/concepts/decorator-pipelines.mdx).

### Changed
- **The decorator attachment predicate takes `HandlerMetadata` (breaking — source).** A decorator's optional
  `AppliesTo` predicate is now `public static bool AppliesTo(HandlerMetadata handler)` (use `handler.RequestType`
  for request-based checks), giving custom decorators the same handler-attribute-driven attachment the framework's
  built-in decorators use. `HandlerMetadata` carries `HandlerType`/`RequestType`/`ResponseType`. The older
  `AppliesTo(System.Type request)` is reported as `ELPIPE002` rather than silently ignored.
- **`IAuthorizationPolicy` no longer carries `Name`.** A policy's name lives on `[AuthorizationPolicy("name")]`
  or the registration call (one source of truth, and the compile-time metadata a future analyzer uses).
- **EF Core entity participation is now configuration-driven (breaking — source).** The `[DbEntity]`
  marker is removed. An entity opts into a generated context through `[EntityConfiguration]` placed on its
  `IEntityTypeConfiguration<T>` implementation — the single source of truth that drives **both** the
  entity's generated `DbSet<T>` and its `Configure(...)` application (emitted as a reflection-free
  `modelBuilder.ApplyConfiguration<T>(...)` call). There is no separate entity marker, so a configured
  entity is a discovered entity, and only a configuration carrying `[EntityConfiguration]` participates (a
  bare `IEntityTypeConfiguration<T>` is ignored — the previous "schema-only configuration applied without a
  DbSet" path is gone). A single `[EntityConfiguration]` class may implement `IEntityTypeConfiguration<T>`
  more than once, contributing one `DbSet` and one `Configure(...)` call per entity. Scopes move from
  `[DbEntity(scopes)]` to `[EntityConfiguration(scopes)]` with unchanged semantics. The generated
  `IAppDbContext` **interface is removed**: the database is application logic accessed directly (no
  repository *and* no context interface), so `[GenerateDbSets]` now goes on the **concrete partial
  `DbContext`** — the generator emits the `DbSet<T>` properties and `ConfigureEntities` onto the context
  itself — and handlers inject the concrete `DbContext`, not an interface. A new `ELEFC001` warning reports
  an `[EntityConfiguration]` that implements no `IEntityTypeConfiguration<T>`. To upgrade: delete
  `[DbEntity]` from entities and add `[EntityConfiguration]` to each entity's configuration class (writing
  one where an entity had none); move `[GenerateDbSets]` from the `IAppDbContext` interface onto the
  concrete `DbContext`, delete the interface, and change handler/service dependencies from `IAppDbContext`
  to the concrete context. See [Entity Framework Core](docs/capabilities/entity-framework.mdx).
- **Decorator generic-constraint filtering now honors self-referential constraints.** A decorator
  constrained `where TResponse : IResultFailureFactory<TResponse>` (the canonical no-reflection way to
  build a failure result, e.g. in a validation decorator) is now attached only to `Result`-returning
  handlers and cleanly elided from handlers whose response doesn't implement the interface — previously
  the self-reference was treated permissively, which could emit a constraint-violating registration.
- **`Unit` moved to the `Elarion.Abstractions.Results` namespace (breaking — source).** The framework's
  no-value `Unit` type was in the root `Elarion.Abstractions` namespace that every handler imports for
  `IHandler`/`Result`/`AppError`, so a consuming app with its own `Unit` domain type hit `CS0104`
  ambiguity. `Unit` now lives in `Elarion.Abstractions.Results`; code that names it directly (e.g.
  returning `Result<Unit>`) adds `using Elarion.Abstractions.Results;`. The `IHandler<T>` no-content
  sugar and `Result.Success()` are unaffected, so most handlers need no change.
- **Source generators now ship inside their runtime packages (breaking — packaging).** The
  standalone `Elarion.Generators` and `Elarion.EntityFrameworkCore.Generators` analyzer packages are
  no longer published. The Elarion generator's analyzer is bundled into the **`Elarion`** package and
  the EF Core generator's analyzer into the **`Elarion.EntityFrameworkCore`** package, so referencing
  the runtime/marker package is now sufficient — no separate analyzer `PackageReference` and no
  `PrivateAssets="all"` wiring. Because NuGet analyzer assets are not transitive, each analyzer lives
  in exactly one package: application libraries and hosts that need the Elarion generator reference
  `Elarion` directly, and any assembly declaring `[EntityConfiguration]`/`[GenerateDbSets]` types references
  `Elarion.EntityFrameworkCore` directly. This fixes the silent failure where a separate entity
  assembly referencing only the EF Core marker package emitted no manifest and produced zero `DbSet`s.
  To upgrade: remove the `Elarion.Generators` / `Elarion.EntityFrameworkCore.Generators`
  `PackageReference`s; add a direct `Elarion` reference to host projects that previously relied on the
  standalone generator package.
- **`ELMOD002` is now a uniform location-based rule (breaking — analyzer).** The boundary analyzer
  previously flagged only a fixed set of module-internal *kinds* (`[Service]`, handler,
  `[EntityConfiguration]`) and never entities. It now flags **any** cross-module dependency (constructor
  parameter, field, or property) on a type declared *inside* another `[AppModule]` — entity, DTO,
  `[Service]`, handler, or `[EntityConfiguration]` alike — unless that type is a published `[ModuleContract]`.
  Everything *outside* every module (the shared kernel and platform-capability ports) stays shareable, and
  foundation (`Core`) modules get no exemption. A module can therefore *own* its data by placing entities in
  its own namespace (the on-ramp to a bounded context), while shared infrastructure belongs on ports outside
  the modules. To upgrade: route a flagged cross-module dependency through a `[ModuleContract]`, a
  platform-capability port outside the modules (the port/adapter pattern), or the shared kernel — see
  [Cross-module communication](docs/concepts/cross-module-communication.mdx).

### Fixed
- **Generated TypeScript JSON-RPC client now type-checks under `erasableSyntaxOnly`.** The client emitted
  by `@swimmesberger/elarion-jsonrpc-client-generator` declared its error classes (`RpcError`,
  `RpcTransportError`) with TypeScript **constructor parameter properties**, which are rejected when a
  consumer sets `"erasableSyntaxOnly": true` — now the default in `npm create vite@latest -- --template
  react-ts` (TypeScript 6 emits `TS1294`). The classes now declare their fields and assign them in the
  constructor body, so a freshly scaffolded Vite/React app type-checks the generated client without
  editing its `tsconfig`. The public API (constructor signatures, `.code`/`.data`/`.status` members) is
  unchanged.

## [0.2.0] - 2026-06-19

First stable release.

### Added
- **Handlers as event consumers (preferred form).** A class-level `[ConsumeEvent]` on an
  `IHandler<TEvent, Result<T>>` (or the new `IHandler<TEvent>` sugar) whose request *is* the event
  makes a handler a first-class event consumer, dispatched through its full decorator pipeline
  (tracing, resilience, validation, cache-invalidation) — the `[Service]`-method form remains a
  lightweight alternative. The role is inferred from the response type: `Result<Unit>` (the
  `IHandler<TEvent>` sugar) is a fan-out subscriber whose failed `Result` surfaces as an
  `EventConsumerFailedException`; a domain handler returning `Result<T>` (`T ≠ Unit`) is the single
  `RequestAsync` responder. Integration handlers are fan-out only (`ELEVT005`).
- `Elarion.Abstractions`: a `Unit` no-value type, a non-generic `Result`, and the `IHandler<T>`
  convenience interface (sugar for `IHandler<T, Result<Unit>>` via a default interface method that
  bridges the non-generic `Result`), so no-content handlers stay ergonomic without touching the
  decorator pipeline or handler generator.
- `Elarion.Messaging.InMemory`: the simple, best-effort **in-memory integration-event
  (Plane B) bus**, commit-gated by the EF Core DbContext transaction (`AddInMemoryIntegrationEventBus`;
  `AddInMemoryEventBus` also wires the `Elarion` domain tier). Events are buffered per scope and
  delivered after commit by a hosted pump, with the package's EF Core interceptors flushing after
  commit and discarding on rollback automatically — no hand-written transaction decorator and no
  public dispatch-scope seam. A non-durable sibling of the EF Core outbox.
- `Elarion.Messaging.Outbox`: a durable EF Core transactional outbox `IIntegrationEventBus`
  (Plane B). Each integration event is recorded as an `OutboxMessage` row in the caller's `DbContext`
  (committed atomically with the business data, discarded on rollback) and delivered after commit by a
  hosted worker that polls, claims via a provider-neutral conditional-update lease (safe across
  instances, reclaimed after a crash), dispatches to integration consumers on isolated scopes
  (at-least-once — consumers must be idempotent), and finalizes/purges. `UseElarionOutbox(ModelBuilder)`
  adds the table (partial pending index); `AddElarionOutbox<TDbContext>()` wires the tier.
- Per-module `ConfigureDefaultServices` aggregation (`ModuleDefaultServicesGenerator`) that auto-wires
  and feature-gates each module's handlers, services, validators, scheduled jobs, and event consumers,
  so a disabled module registers none of them and authors no longer hand-wire `Add{Module}…` calls.
  Scheduled jobs and event consumers are now module-feature-gated and module-scoped only — the previous
  flat assembly-wide registration methods were removed; a job/consumer that falls under no module is
  reported (`ELSG010`/`ELEVT003`).
- Composite, multi-column offset sorts: `SortMapBuilder.ThenBy` chains fixed-direction tiebreakers and
  a new `SortDirection` enum sets per-entry directions, so a non-unique sort column gets a stable
  trailing key. A client `-`/`+` prefix now flips only the entry's primary column.
- Restructured documentation into a navigable, multi-page guide under [`docs/`](docs/), covering
  getting started, core concepts, JSON-RPC, scheduling, resilience, EF Core, telemetry, and
  reference material.

### Changed
- **Breaking:** blob storage is now streaming-first. `IBlobStore.SaveAsync` takes a
  `BlobUploadRequest` plus a `Stream`, and `GetAsync` is replaced by `OpenReadAsync` returning a
  disposable `BlobDownload` (metadata + open content stream). The `byte[]`/file save styles and the
  buffered/copy-to read styles move to `BlobStoreExtensions` (`SaveAsync(byte[])`, `SaveFromFileAsync`,
  `DownloadContentAsync`, `ReadAllBytesAsync`, `DownloadToAsync`), so `SaveFromFileAsync` no longer
  leaks a local-filesystem assumption onto the interface and a new backend implements only the
  primitives. `BlobUploadRequest.ContentLength` is an optional hint while the recorded `Size` is
  always the actual bytes written. The PostgreSQL store streams seekable writes straight into `bytea`,
  and streams a non-seekable source without buffering when `ContentLength` is supplied (verifying it
  against the actual bytes so `Size` stays truthful), buffering only when the hint is absent; it
  documents a `GetStream`
  read-streaming upgrade path. The shape follows the major blob SDKs (S3/Azure/GCS) so an alternative
  backend drops in cleanly.
- **Breaking:** keyset pagination is declared off the entity. The `[Keyset]` attribute is now generic
  (`[Keyset<TEntity>]`) and goes on a dedicated partial class that the generator fills with the
  `IKeysetDefinition<TEntity>` implementation and a static `Definition`. An entity can have any number
  of orderings, each in its own keyset class. Handlers pass the definition explicitly
  (`source.ToKeysetPageAsync(request, MyKeyset.Definition, selector)`), making keyset symmetric with
  offset paging; the per-entity zero-argument convenience overload is removed. A non-partial or nested
  keyset class reports `ELKEY005`.
- Dedicated documentation for handler caching (`[Cacheable]`, `[CacheInvalidate]`) and current-user
  access (`ICurrentUser`).
- Provider-neutral blob storage contracts and a PostgreSQL-backed blob storage package with EF Core
  model configuration.
- Project health files: `CONTRIBUTING.md`, `SECURITY.md`, `CODE_OF_CONDUCT.md`, this changelog, and
  GitHub issue/PR templates.
- Project logo and icon.

## [0.1.0] - Unreleased

Initial preview line.

### Added
- Module-based application framework with `[AppModule]`, compile-time handler/service/validator
  registration, and a module bootstrapper generator.
- `IHandler<TRequest, TResponse>` use-case model with `Result<T>` and transport-agnostic `AppError`.
- Generated decorator pipelines with assembly/module/handler scoping.
- Declarative handler caching backed by `HybridCache`.
- Transport-neutral JSON-RPC: dispatcher, ASP.NET Core endpoint mapping, batch execution, build-time
  schema export, and a TypeScript/Zod client generator.
- In-memory scheduler with source-generated jobs, fixed-rate/fixed-delay/cron schedules, overlap and
  misfire policies, and runtime one-off jobs.
- Resilience policies (`[ResiliencePolicy]`, `[Resilient]`) with handler and scheduler integration,
  backed by a pluggable runtime (default: Microsoft.Extensions.Resilience / Polly).
- Optional Entity Framework Core source generation for `DbSet`s and entity configuration.
- OpenTelemetry-compatible tracing and metrics for JSON-RPC, scheduling, caching, and resilience.

[Unreleased]: https://github.com/swimmesberger/Elarion/compare/v0.7.0...HEAD
[0.7.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.7.0
[0.6.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.6.0
[0.5.2]: https://github.com/swimmesberger/Elarion/releases/tag/v0.5.2
[0.5.1]: https://github.com/swimmesberger/Elarion/releases/tag/v0.5.1
[0.5.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.5.0
[0.4.6]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.6
[0.4.5]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.5
[0.4.4]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.4
[0.4.3]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.3
[0.4.2]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.2
[0.4.1]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.1
[0.4.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.4.0
[0.3.2]: https://github.com/swimmesberger/Elarion/releases/tag/v0.3.2
[0.3.1]: https://github.com/swimmesberger/Elarion/releases/tag/v0.3.1
[0.3.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.3.0
[0.2.21]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.21
[0.2.20]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.20
[0.2.19]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.19
[0.2.18]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.18
[0.2.17]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.17
[0.2.16]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.16
[0.2.15]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.15
[0.2.14]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.14
[0.2.13]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.13
[0.2.12]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.12
[0.2.11]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.11
[0.2.10]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.10
[0.2.9]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.9
[0.2.8]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.8
[0.2.7]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.7
[0.2.6]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.6
[0.2.5]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.5
[0.2.4]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.4
[0.2.3]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.3
[0.2.2]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.2
[0.2.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.2.0
[0.1.0]: https://github.com/swimmesberger/Elarion/releases/tag/v0.1.0
