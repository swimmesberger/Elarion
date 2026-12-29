---
type: Plan
title: "Plan 0154: Fewer packages, with closed internals"
description: "The map of every package with its target and reason, the merges in an order that keeps the solution building, how each remaining use of an internal member is closed, and the order with spec 0155."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# Plan 0154: Fewer packages, with closed internals

Creates [ADR-0305](../docs/decisions/0305-a-package-is-a-battery-and-keeps-its-internals.md). Relies on
[ADR-0306](../docs/decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md), which is built first
([plan 0155](0155-a-store-registers-when-it-is-used.plan.md)).

## The map

Every package of `src/` at commit c34eb1e8. ᴺ marks a package that has never been released. "Core" and "battery" are those of
ADR-0305. "With" names a design made on the same day in a branch of its own, which decides that the feature behind the row stays, goes
or changes. ADR-0300, 0301, 0303, 0309, 0310, 0317 and 0318 were accepted on 2026-12-28 and are not merged; ADR-0311 to 0313 are proposed.

- ADR-0300, 0301: hints between nodes; the handler cache in the memory of each node
- ADR-0303: EF Core as an adapter
- ADR-0309, 0310: actors in one process; role leases that only elect
- ADR-0311 to 0313: mail and webhooks
- ADR-0317, 0318: opt-in operator modules; the audit trail's reader

96 packages become 62.

#### Core: 15 → 8

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Abstractions` | stays | Referencer: contract assemblies | |
| `Elarion` | stays | The core. Takes in the in-memory event bus and the handler cache | ADR-0300, 0301; ADR-0303 |
| `Elarion.Validation` | stays | Core, with a dependency: `Microsoft.Extensions.Validation`. Hosts without ASP.NET Core validate too | |
| `Elarion.AspNetCore` | stays | Dependency: ASP.NET Core | |
| `Elarion.Sql` | stays | Referencer: libraries without a provider. Takes in paging, migrations and tenant stores | |
| `Elarion.Sql.PostgreSql` | stays | Dependency: Npgsql. Takes in the stores of what core declares | |
| `Elarion.Paging` | → `Elarion.Sql` | No dependency; `Elarion.Sql` references it anyway | |
| `Elarion.Migrations` | → `Elarion.Sql` | No dependency; every database package needs it | |
| `Elarion.Sql.Tenancy` ᴺ | → `Elarion.Sql` | No dependency; both database packages need it | |
| `Elarion.Idempotency.PostgreSql` ᴺ | → `Elarion.Sql.PostgreSql` | Store of core | |
| `Elarion.Auditing.PostgreSql` ᴺ | → `Elarion.Auditing` | Battery: the audit trail with its store, reader, operator module and page. The new name: it has no dependency | ADR-0317 |
| `Elarion.Authorization.PostgreSql` ᴺ | → `Elarion.Sql.PostgreSql` | Store of core. `ResourceGrantSql`, which generated filters call, goes to `Elarion.Sql`, so that a module needs no Npgsql | |
| `Elarion.Coordination.PostgreSql` | → `Elarion.Sql.PostgreSql` | Store of core: the role leases that queues use | |
| `Elarion.RateLimiting` ᴺ | stays | Core, with a dependency: `System.Threading.RateLimiting`. Hosts without ASP.NET Core limit too | |
| `Elarion.Messaging.InMemory` | → `Elarion` | Core: events between modules. No dependency once EF Core is gone and two interfaces are in `Elarion.Abstractions`; the host still names it | ADR-0303 |

#### Transports and the build: 10 → 10

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.AspNetCore.Mcp` | stays | Dependency: the MCP SDK | |
| `Elarion.AspNetCore.OpenApi` | stays | Dependency: `Microsoft.AspNetCore.OpenApi` | |
| `Elarion.AspNetCore.ProxyIdentity` | stays | Dependency: JwtBearer | |
| `Elarion.AspNetCore.SchemaGeneration` | stays | Referencer: the build | |
| `Elarion.AspNetCore.WebUi` ᴺ | stays | Build tool; carries the UI packages of modules | ADR-0317 |
| `Elarion.Schema` ᴺ | stays | Referencer: the build, MCP | |
| `Elarion.JsonRpc` | stays | Referencer: custom transports without ASP.NET Core | |
| `Elarion.Grpc` | stays | Dependency: `Grpc.Core.Api`; referencer: hosts without ASP.NET Core | |
| `Elarion.Grpc.AspNetCore` | stays | Dependency: grpc-dotnet | |
| `Elarion.Templates` ᴺ | stays | Referencer: `dotnet new` | |

#### Databases beside PostgreSQL, EF Core, Identity: 11 → 4

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Sql.Sqlite` | stays | Dependency: SQLite's native binary | |
| `Elarion.EntityFrameworkCore` | stays | Battery. Dependency: EF Core | ADR-0303 |
| `Elarion.EntityFrameworkCore.UnitOfWork` | → `Elarion.EntityFrameworkCore` | Needs EF Core and nothing more | ADR-0303 |
| `Elarion.Migrations.EntityFrameworkCore` | → `Elarion.EntityFrameworkCore` | Needs EF Core and nothing more | ADR-0303 |
| `Elarion.Auditing.EntityFrameworkCore` | goes | Change capture goes as a feature | ADR-0303 |
| `Elarion.Authorization.EntityFrameworkCore` | → `Elarion.EntityFrameworkCore` | Needs EF Core and nothing more | ADR-0303 |
| `Elarion.EntityFrameworkCore.BulkOperations` | stays | Referencer: EF Core applications without Elarion (ADR-0249) | ADR-0303 |
| `Elarion.EntityFrameworkCore.Design` | goes | Slim Designer files go as a feature | ADR-0303 |
| `Elarion.EntityFrameworkCore.Identity` | goes | Identity on EF Core goes as a feature | ADR-0303 |
| `Elarion.AspNetCore.Identity` | goes | One method of one line, for Identity on EF Core | ADR-0303 |
| `Elarion.Identity.PostgreSql` ᴺ | → `Elarion.Identity` | Battery: Identity on the SQL session. Dependency: Identity's stores. The new name: its dependency is not made for PostgreSQL | |

#### Durable work and events: 8 → 7

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Queues` ᴺ | stays | Battery; the primitive below jobs and events (ADR-0275) | |
| `Elarion.Journals` ᴺ | stays | Battery; the primitive below events (ADR-0275) | |
| `Elarion.Messaging.Journals` ᴺ | stays | Core on two batteries: events between modules over queues and journals | |
| `Elarion.Jobs` ᴺ | stays | Battery, with an operator module | ADR-0317 |
| `Elarion.Workflows` ᴺ | stays | Battery, with an operator module | ADR-0317 |
| `Elarion.DurableObjects` ᴺ | stays | Battery | ADR-0309, 0310 |
| `Elarion.Actors` | stays | Battery | ADR-0309, 0310 |
| `Elarion.Actors.PostgreSql` | goes | Snapshots go as a feature | ADR-0309, 0310 |

#### Clients, connections, devices: 14 → 10

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.ClientEvents` | stays | Battery | ADR-0300, 0301 |
| `Elarion.ClientEvents.PostgreSql` | goes | Npgsql only for notifications, which hints between nodes replace | ADR-0300, 0301 |
| `Elarion.ClientEvents.AspNetCore` | stays | Dependency: ASP.NET Core | |
| `Elarion.Connections` | stays | Battery. Takes in calls between nodes and TCP | |
| `Elarion.Connections.PostgreSql` ᴺ | → `Elarion.Connections` | Store of the battery, on the SQL session | |
| `Elarion.Connections.Tcp` | → `Elarion.Connections` | No dependency | |
| `Elarion.Connections.AspNetCore` | stays | Dependency: ASP.NET Core | |
| `Elarion.Devices` | stays | Battery, with an operator module | ADR-0317 |
| `Elarion.Devices.AspNetCore` ᴺ | stays | Dependency: ASP.NET Core | |
| `Elarion.Devices.Client` ᴺ | stays | Referencer: a device | |
| `Elarion.Devices.Updates` ᴺ | stays | Battery, with an operator module | ADR-0317 |
| `Elarion.WebPush` | stays | Battery | |
| `Elarion.WebPush.Sql` ᴺ | → `Elarion.WebPush` | Store of the battery | |
| `Elarion.WebPush.AspNetCore` | stays | Dependency: ASP.NET Core | |

#### Capabilities of handlers and hosts: 18 → 10

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Caching` | → `Elarion` | Core: caching. No dependency once HybridCache is gone | ADR-0300, 0301 |
| `Elarion.Caching.PostgreSql` | goes | There is no second level any more | ADR-0300, 0301 |
| `Elarion.Resilience` | stays | Core, with a dependency: Polly | |
| `Elarion.FeatureFlags.OpenFeature` | stays | Core, with a dependency: OpenFeature | |
| `Elarion.FeatureFlags.FeatureManagement` | stays | Core, with a dependency: Microsoft.FeatureManagement | |
| `Elarion.Settings` | stays | Battery, with an operator module | ADR-0317 |
| `Elarion.Settings.Sql` ᴺ | → `Elarion.Settings` | Store of the battery | |
| `Elarion.Settings.PostgreSql` | goes | Npgsql only for notifications, which hints between nodes replace | ADR-0300, 0301 |
| `Elarion.Settings.Configuration` | → `Elarion.Settings` | Only `Microsoft.Extensions.Configuration` | |
| `Elarion.DataProtection` ᴺ | stays | Battery: protected columns and the key ring. Dependency: Data Protection | |
| `Elarion.DataProtection.PostgreSql` ᴺ | → `Elarion.DataProtection` | Store of the battery, on the SQL session | |
| `Elarion.Settings.DataProtection` | stays | Dependency: Data Protection, which settings without secrets do not need | |
| `Elarion.AppPasswords` | stays | Battery. Gains Npgsql (`text[]` in its mapper) | |
| `Elarion.AppPasswords.PostgreSql` ᴺ | → `Elarion.AppPasswords` | Its only store | |
| `Elarion.AppPasswords.AspNetCore` | stays | Dependency: ASP.NET Core | |
| `Elarion.Agents` ᴺ | stays | Battery. Dependency: AG-UI's types | |
| `Elarion.Agents.PostgreSql` ᴺ | → `Elarion.Agents` | Store of the battery | |
| `Elarion.Agents.Copilot` ᴺ | stays | Dependency: the Copilot SDK | |

#### Files, documents and their protocols: 14 → 10

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Blobs` | stays | Battery | |
| `Elarion.Blobs.AspNetCore` | stays | Dependency: ASP.NET Core. Takes in tus | |
| `Elarion.Blobs.Tus` | → `Elarion.Blobs.AspNetCore` | The same dependency as `Elarion.Blobs.AspNetCore` | |
| `Elarion.Blobs.Azure` | stays | Dependency: Azure SDK | |
| `Elarion.Blobs.PostgreSql` | stays | Dependency: Npgsql, for a battery with other stores | |
| `Elarion.Spreadsheets` | stays | Battery. Dependency: Sylvan | |
| `Elarion.Typst` | stays | Battery. Native tool | |
| `Elarion.Calendars` | stays | Battery: iCalendar files, used without WebDAV | |
| `Elarion.Contacts` | stays | Battery: vCard files, used without WebDAV | |
| `Elarion.WebDav` | stays | Battery: WebDAV, CalDAV, CardDAV. Gains Npgsql through app passwords | |
| `Elarion.WebDav.PostgreSql` ᴺ | → `Elarion.WebDav` | Its only store | |
| `Elarion.CalDav` | → `Elarion.WebDav` | Cannot be used without `Elarion.WebDav`; 11 internal uses | |
| `Elarion.CardDav` | → `Elarion.WebDav` | Cannot be used without `Elarion.WebDav`; 11 internal uses | |
| `Elarion.WebDav.AspNetCore` | stays | Dependency: ASP.NET Core | |

#### Testing: 6 → 3

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.Testing` ᴺ | stays | Referencer: test projects | |
| `Elarion.Testing.Sql` ᴺ | → `Elarion.Testing` | Test projects have a database package anyway | |
| `Elarion.Connections.Simulation` | → `Elarion.Testing` | Only test projects reference it | |
| `Elarion.Testing.AspNetCore` ᴺ | stays | Dependency: ASP.NET Core's test host | |
| `Elarion.Connections.AspNetCore.Simulation` | → `Elarion.Testing.AspNetCore` | Only test projects reference it; needs ASP.NET Core | |
| `Elarion.Testing.PostgreSql` ᴺ | stays | Dependency: Testcontainers | |
#### Not at that commit

| Package | Is or goes to | Reason | With |
|---|---|---|---|
| `Elarion.ClientCommands` ᴺ (on `main` since ADR-0293) | stays | Battery; devices build on it. Its store is in it already | |
| `Elarion.Mail` | new | Battery, with its store and operator module | ADR-0311 |
| `Elarion.Webhooks` | new | Battery: outgoing webhooks, with their store and operator module | ADR-0312 |
| `Elarion.WebhookReceivers.AspNetCore` | new | Battery: incoming webhooks, used without the outgoing ones. Dependency: ASP.NET Core | ADR-0313 |

With the four of the table, there are 66 packages.

#### npm: 9 → 9

| Package | With |
|---|---|
| `@swimmesberger/elarion-client-generator` | |
| `@swimmesberger/elarion-contributions` | |
| `@swimmesberger/elarion-pwa` | |
| `@swimmesberger/elarion-ui-headless` | |
| `@swimmesberger/elarion-ui` | |
| `@swimmesberger/elarion-webpush` | |
| `@swimmesberger/elarion-jobs` (`Elarion.Jobs/web`) | ADR-0317 |
| `@swimmesberger/elarion-devices` (`Elarion.Devices/web`) | ADR-0317 |
| `@swimmesberger/elarion-device-updates` (`Elarion.Devices.Updates/web`) | ADR-0317 |

A new operator module brings its UI package the same way, in the `web/` folder of its battery:
settings, the audit trail and workflows (ADR-0317), mail and webhooks.

#### Projects of `src/` that are no package

They ship inside one: `Elarion.Abstractions.Generators` in `Elarion.Abstractions`; `Elarion.Generators` and
`Elarion.Generators.CodeFixes` in `Elarion`; `Elarion.Sql.Generators` in `Elarion.Sql`; `Elarion.Spreadsheets.Generators`;
`Elarion.EntityFrameworkCore.Generators`; `Elarion.EntityFrameworkCore.Identity.Generators`;
`Elarion.AspNetCore.SchemaGeneration.Tool`; `Elarion.AspNetCore.WebUi.Tool`.

## Order

Every step is a pull request, or a few, after which the solution builds and the tests pass.

| Step | What | Spec |
|---|---|---|
| 1 | Capabilities, the attribute on contracts, the gates, the test with an empty host | 0155 |
| 2 | The check against new internals | 0154 |
| 3 | What blocks a merge: tenancy's use of `Elarion`, the two interfaces of the session, the SQL of shares | 0154 |
| 4 | The merges, below, and the admission rule in its places | 0154 |
| 5 | The remaining pairs of internals | 0154 |

Step 2 depends on nothing. A merge that puts a table into a package that did not bring one waits for the gate of that store in step 1.
The channel for hints between nodes (ADR-0300, slice 1) goes before the merges, because it changes files that they move. No step
blocks a release. Steps 1 to 4 belong into one release if they can, so that an application adapts once.

**Built**: every step and every merge; the map above is what `src/` holds, 66 packages with the four of the table. Merges 1 to 11 came with steps 1 to 5.
The designs behind the others took their packages away: ADR-0309 `Elarion.Actors.PostgreSql` (merge 16), ADR-0300 and ADR-0301 the four packages of
merges 14 and 15, with the cache now in `Elarion`, and ADR-0303 the four EF Core packages that go. The rest of merge 12 (`UnitOfWork`, `Migrations` and
`Authorization` into `Elarion.EntityFrameworkCore`) and merge 13 (the in-memory bus into `Elarion`) came last. Merge 12 has one effect beside the
references: the default that compares a context's model with the schema snapshot in `db status` now comes with every reference to the adapter. It holds
no table, worker or connection, so ADR-0306 lets it register by reference.

## Step 3: what blocks a merge

- **`Elarion.Sql.Tenancy` → `Elarion`.** It uses `JobRun` (whether this run is a job, its id, its command type) and
  `JobCatalog.TryFor`. `IJobContext` gets `CommandType` for the first and `ScheduledInEveryStore` for the second, and
  `IJobDescriptorSource` becomes public in `Elarion.Abstractions.Jobs`; workflows need it as well. The registration of `ITenantContext` moves from `AddElarionTenantStores` to
  `UsePostgreSqlTenantStores` and `UseSqliteTenantStores`; those packages reference `Elarion`.
- **`Elarion.Messaging.InMemory` → `Elarion.Sql`.** `ISqlSessionParticipant`, `ISqlSessionEnlistment` and `SqlSavepointAction` move to the
  assembly `Elarion.Abstractions`, with their namespace. They need `System.Data.Common` only. ADR-0303 adds a member to the first.
- **`ResourceGrantSql`** moves from `Elarion.Authorization.PostgreSql` to `Elarion.Sql`, with its namespace. A generated filter calls it in
  the module's assembly, which would otherwise have to reference `Elarion.Sql.PostgreSql`, and with it Npgsql.

## Step 4: the merges

Each one: move the files into a folder named after the old package, delete the project, replace its references in `src/`,
`tests/`, `samples/` and the template, and adapt `Elarion.slnx`, the refusals and diagnostics that name the package, the
package page and the changelog. Namespaces stay.

| # | Into | From | Note |
|---|---|---|---|
| 1 | `Elarion.Sql` | Paging, Migrations | |
| 2 | `Elarion.Sql` | Sql.Tenancy | after step 3 |
| 3 | `Elarion.Sql.PostgreSql` | Idempotency, Authorization, Coordination | after step 3 (the SQL of shares). It gains a reference to `Elarion`. `src/Shared/SqlStores` must be compiled in once |
| 4 | Agents, AppPasswords, WebPush | their store | |
| 5 | `Elarion.Settings` | Settings.Sql, .Configuration | Settings.PostgreSql keeps its name until ADR-0300 removes it: a merge would give an SQLite host Npgsql |
| 6 | `Elarion.DataProtection` | DataProtection.PostgreSql | |
| 7 | `Elarion.Connections` | .PostgreSql, .Tcp | |
| 8 | `Elarion.WebDav` | .PostgreSql, CalDav, CardDav | after merge 4 (app passwords) |
| 9 | `Elarion.Testing`, `.AspNetCore` | Testing.Sql, both simulation packages | after merge 7 |
| 10 | `Elarion.Blobs.AspNetCore` | Blobs.Tus | |
| 11 | `Elarion.Auditing`, `Elarion.Identity` | the new names of Auditing.PostgreSql and Identity.PostgreSql | |
| 12 | `Elarion.EntityFrameworkCore` | UnitOfWork, Migrations, Authorization; the other four EF Core packages go | with ADR-0303, whose types leave the core in the same step |
| 13 | `Elarion` | Messaging.InMemory | after step 3 and after ADR-0303 took EF Core out of it |
| 14 | `Elarion` | Caching; Caching.PostgreSql goes | with ADR-0301 |
| 15 | gone | ClientEvents.PostgreSql, Settings.PostgreSql | with ADR-0300 |
| 16 | gone | Actors.PostgreSql | with ADR-0309 |

Merges 1 to 10 take away 21 packages and depend on no other design. 12 to 16 take away 13 and waited for the designs they name.

Merges 1 and 3 were tried on a copy of the repository, with the audit trail in merge 3. `Elarion.Sql.PostgreSql` compiled with no error once the shared source was
not included twice. The other merges were not compiled. A script that merges the project graph, with the edges of step 3 gone, finds no cycle, and
`Elarion` references `Elarion.Abstractions` only.

## Steps 2 and 5: internals

`tools/check_repo.py` reads every `InternalsVisibleTo`, in projects and in source. Allowed are `Elarion.Tests` and
`Elarion.Benchmarks`, and nothing else.

36 grants existed, one of them new with client commands, and 31 of the 35 counted for this plan were used. The other four go at once: `Elarion.Sql` to `Elarion.Jobs` and to `Elarion.Sql.Tenancy`,
`Elarion.WebDav` to `Elarion.WebDav.AspNetCore` and to `Elarion.WebDav.PostgreSql`. A build confirms each, because an internal constant leaves
no trace in the metadata that was counted.

77 uses in 20 pairs remained after step 3 and the merges. They are closed as follows:

| User → owner | Uses | How it is closed |
|---|---|---|
| Jobs → `Elarion` | 9 | `IJobRunStore`, `JobListing`, `JobAttemptReport`, `ResolvedJobSchedule` become public in the namespace `Elarion.Jobs`; `ScheduleClock` moves to `Elarion.Jobs` |
| Workflows → `Elarion` | 9 | Marks and frames of after-commit work become public members of `AfterCommitWork`; `UnitOfWorkRuns` and the failure answers a public seam in `Elarion.Pipeline`; `OwnFlow` is shared source already |
| DurableObjects → `Elarion` | 4 | The same members as workflows |
| Testing → `Elarion` | 4 | `IJobTestSupport` becomes public, as the ones of queues and journals are; `PlainCommandHint` is shared source |
| Devices.Updates, Devices.AspNetCore → Devices | 15 | `DeviceKinds` becomes public in Devices; what updates write and read with a device is the contract `IDeviceNotes`, which only the PostgreSQL store has; `IDeviceLinks.CanServeAsync` answers whether this node may serve a device |
| Sql.PostgreSql, Sql.Sqlite → Sql | 8 | A public contract for a database provider in `Elarion.Migrations`; `TenantStoreComposition` becomes public there |
| Identity → Sql | 3 | `SqlCommandExecution` and the two statement helpers become public for generated code and stores |
| Connections → Abstractions | 5 | A connection's transitions are made through `ClientConnectionState.Registration`, which its registry holds; `InvokeAsync` becomes public |
| `Elarion` → Abstractions | 4 | Read-only properties of `AuthorizationOptions` and `ValidationErrorData.Flatten` become public |
| JsonRpc → Schema | 4 | `OperationSchemaExporter.ExportRequest` |
| Testing → Connections | 3 | `TcpStreamConnection`: a TCP connection over a given stream |
| AspNetCore.WebUi → AspNetCore | 2 | Shared source |
| Grpc → `Elarion` | 2 | `SignInEndedFailure` becomes public |
| One each: Copilot → Agents, AppPasswords.AspNetCore → AppPasswords, Devices → `Elarion`, EntityFrameworkCore → Sql (goes with ADR-0303), Testing.AspNetCore → Testing | 5 | `AgentToolReply.Error`, `AppPasswordMatch.IsStored`, `EachInTransaction`, `Durations` and `MarkCommitted` become public |

A member that only framework packages and generated code need carries `[EditorBrowsable(Never)]`.

## Data

No table, stream or stored value changes. A test starts a database made with the packages before the moves and finds no pending
migration.

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001, FR-010 | Review, with the map; the package page is the map afterwards |
| FR-002, FR-003 | The existing tests of every store, with only project references changed; `PackageMovesTests` compares each stream and the checksums of its scripts with those before the moves |
| FR-004 | The empty host of spec 0155 |
| FR-005, FR-006, FR-011 | `PackageGraphTests` over the project graph: the third-party dependencies each package may have, no path from `Elarion.Sql` to `Elarion`, `Elarion` with one project reference. A module with shares compiles against `Elarion.Sql` alone |
| FR-007, FR-008 | `tools/tests`: a project with a foreign grant fails |
| FR-012 | `tools/tests`: a package without a row on the package page fails |
| FR-009 | `PackageNamesTests`: every package name in a refusal and a diagnostic is a project of `src/`; the link check of the website |

## Edits outside `src/` and `tests/`

- `AGENTS.md`: under "Architecture boundaries", the package rule in three sentences with ADR-0305, and "no package opens its
  internals to another". The paths under "Commands" stay.
- `.github/instructions/framework.instructions.md`: the package layout, and the places that name a removed package.
- `.github/instructions/csharp.instructions.md`: the three ways to use a member of another package.
- The admission rule (ADR-0307): `AGENTS.md`, after "One building block per behavior"; the questions in `.agents/skills/adr` and
  `.agents/skills/spec`; `tools/check_repo.py` compares the packages of `src/` with the rows of the package page.
- `docs/reference/packages.mdx`: rewritten from the map, with the list of core, "Dependency rules" and "Typical references". Every other `.mdx`
  page that names a removed package.
- `docs/consolidation.md`: section 3 is done. `docs/architecture.md`: its example of a provider package is `Elarion.Caching`.
- `CHANGELOG.md`: its preamble says that any release before 1.0 may break, not only a minor one; a table of removed package → package, under "Removed", and the packages that gain Npgsql.
- `.agents/skills/elarion`: package names in its instructions.
- Samples, `src/Elarion.Templates`, `tests/Elarion.AotHost`, `tests/Elarion.Benchmarks.WebApp`: references.
- On nuget.org, by the maintainer after the release: the 23 released packages are deprecated with their replacement, and
  the `0.5.3-preview` builds of the 13 others are unlisted.
