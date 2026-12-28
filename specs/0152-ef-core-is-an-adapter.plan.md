---
type: Plan
title: "Plan 0152: EF Core is an adapter"
description: "Nine slices that close the EF Core adapter: the guards, a context without transactions of its own, the in-process bus without EF Core, Identity, the remaining removals, the LINQ contracts, the published pages, and the baseline script of an application whose own migrations created the framework's tables, with every file and text to change and the test of each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:30:00Z }
status: draft
---
# Plan 0152: EF Core is an adapter

The decisions and the two lists (kept, removed) are in
[ADR-0303](../docs/decisions/0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md). Package names below are those of
today. The [consolidation page](../docs/consolidation.md), section 3, is about how packages are cut; this plan only says what
the features need.

## What was tried

A spike (EF Core 10.0.16, SQLite for behaviour, the Npgsql provider for the model only) settled what the design rests on. An
independent review of the design then ran the move on PostgreSQL 17. The rows marked *review* are its findings; those on `db
dump`, on lists and on enums were repeated on SQLite with today's `main` before they were accepted here, the one on arrays was
not.

| Question | Answer |
|---|---|
| Can a guard refuse a context's own transaction and leave the one of `SaveChanges`? | Yes, with a transaction interceptor that knows whether the context is saving. It holds synchronously, asynchronously and after a failed save. |
| What else does the guard hit? | `EnsureCreated`, `MigrateAsync`, and the bulk verbs, which begin through EF Core. `EnsureCreated` in a unit of work works, and so does a begin on the `DbConnection` that is handed to the context. EF migrations as plan steps are not affected: they run their commands on the plan's connection. |
| Is there a reason to keep `RunEachInTransactionAsync` on a context, such as a retrying execution strategy? | No. A retrying strategy already throws inside a unit of work. |
| Does the method on the unit of work serve a context? | Yes, except that unsaved changes made before the list are committed by the first item. That is FR-005. |
| Can one type be a `[SqlRecord]` and an entity at once? | Yes. Both sides write in one transaction and a foreign key between them holds. The session does not see the context's unsaved changes. |
| What does `dotnet ef migrations add` write when an entity leaves the model? | `DropTable`, also for the accounts. `ExcludeFromMigrations()` first avoids it, unless an entity that stays refers to the one that goes: then the foreign key is dropped. So EF Core's migrations end before the first table moves. |
| What replaces `HasElarionJsonStringArray`? | On SQLite EF Core's own mapping has the same column and JSON, but throws for an empty string, which the old method read as an empty array (*review*). On PostgreSQL it is `text[]`, which is another type: an application there keeps its column with a value converter of its own, or changes the type in a script. On the session `[SqlJson] string[]` reads the old column. |
| Does a new database work once the application's migrations and a store's stream both create a table? (*review*) | No, already today: the stream runs first, and the application's step fails because the table exists. A deployed database works, so only tests, developers and new tenants notice. `db dump` fails the same way, and with `--database <a copy of the deployed one>` it writes a script without a single table and reports success. |
| What does a baseline script have to look like then? | Without the tables the streams create, and with `ALTER TABLE … ADD COLUMN` for the application's own columns on them. A script made that way gave a new database the same tables and columns as the deployed one. Slice 9 writes it. |
| Does the method on the unit of work serve a context that is **not** on the session? (*review*) | No, and nothing says so: the list reports its items as committed and the rows are not written. The bus registration without a type argument delivers before such a context commits. |
| Does the first item see fresh rows? (*review*) | No. An entity the list was read with is still tracked, so the first item works on its old values, also under a lock. The method on the context clears the change tracker first; the one on the unit of work does so only after an item. FR-005 asks for it before the first one too. |
| Do both sides store a `[Flags]` enum the same way? (*review*) | No. EF Core with `UseElarionEnumStringConversions` writes `Read, Write`, the session a number. On SQLite the session reads such a text as `None`, without an error. |

## Slices

Each is one pull request and green by itself. 1 and 9 come first, in any order; 2, 4 and 5 do not need each other, but all edit
`adapter-surface.txt` and the list of check 12, so they land one after another; 3 needs 2; 6 comes after 3, 4 and 5; 7 needs 2
to 5 and 9; 8 comes last. Slice 9 has the last number and an early place, because other plans refer to the numbers of the rest.
All nine go into one release, the next one from `main`; the maintainer decided on 2026-12-28 against a release with both sides
before it (ADR-0303, rejected alternatives). So `main` is not released until all nine are merged: a release before slice 2 would
be the one decided against, and one after it would lack the page of slice 7, which is the way out of what 2 to 5 remove.

| | Slice | Requirements | Size |
|---|---|---|---|
| 1 | The rule, its words and its first guards | FR-014, FR-017, FR-018, FR-022 | small |
| 2 | A context has no transaction of its own | FR-001 to FR-006 | medium |
| 3 | The in-process bus without EF Core | FR-007, FR-011 | small |
| 4 | Identity leaves EF Core | FR-012, FR-013 | medium |
| 5 | Change capture, Designer files, string arrays go | FR-009 | small, mostly deletion |
| 6 | The LINQ contracts move to the adapter | FR-011, FR-015 | medium, with the package cut |
| 7 | The adapter's page and the page about moving | FR-020, FR-021 | medium |
| 8 | One example per page | FR-016, FR-019 | large, 36 pages |
| 9 | A baseline script without the tables a stream creates | FR-023, SC-002 | small |

FR-008 and FR-010 are held by the tests of the kept features in every slice, and by the test named below.

### 1. The rule, its words and its first guards

- `tools/check_repo.py`, check 12: a dict `EF_CORE` of projects with the reason each may reference EF Core, in the style of
  `AMBIENT`. A `PackageReference` or `ProjectReference` in `src/` or `samples/` whose name contains `EntityFrameworkCore` fails
  outside the dict. So does an entry whose project is gone or has no such reference any more. The dict starts with today's ten
  projects, and slices 3 to 5 shorten it. Tests in `tools/tests/test_check_repo.py`.
- `tests/Elarion.Tests/EntityFrameworkCore/AdapterSurfaceTests.cs` with `adapter-surface.txt`: the public types and members of
  the adapter's assemblies, sorted, one per line. A difference fails and prints the lines and "ADR-0303: an extension needs a
  decision record". The file starts with today's surface, so each later slice shows as deleted lines.
- The words: the table "Texts" below, first part.
- The records ADR-0303 amends get their amendment note, once it is accepted.

### 2. A context has no transaction of its own

- `Elarion.EntityFrameworkCore.UnitOfWork/DbContextSessionParticipant.cs`: `SessionTransactionReplay` also implements
  `ISaveChangesInterceptor`, counts the saves in progress per context, and refuses `TransactionStarting` for a context that is
  not saving. When an application's own interceptor throws before the save begins, EF Core reports no end and the count stays:
  the guard then refuses too little for the rest of the scope, never too much. `Database.UseTransaction` is not refused, since
  the session joins with it.
- The interceptor is not enough in two places, which showed when slice 2 was built, so `SessionOptionsExtension` replaces two
  services of EF Core on such a context. `SessionTransactionManager` is what `context.Database` begins with: inside a unit of
  work EF Core stops a begin before any interceptor, with a message that knows nothing of `IUnitOfWork`. `SessionMigrator`
  refuses `Migrate` before EF Core has written anything: on SQLite EF Core commits its migration lock before it begins, and
  keeps it when the begin fails, so every later migration of that database would wait without end.
- `Elarion.EntityFrameworkCore.BulkOperations/BulkWriteExecutor.cs`, `BeginOwnTransactionAsync`: begin on `DbConnection` and
  hand it over with `UseTransactionAsync`; commit through the returned `IDbContextTransaction`; afterwards the context has no
  transaction and the connection is as open as before.
- `Elarion.Sql`: `ISqlSessionParticipant` gains `string? PendingChanges => null`, a name for what holds unsaved work. The
  context's participant answers with the context's type when `ChangeTracker.HasChanges()`. `RunEachInTransactionAsync` asks the
  session before the first item. The interface gains nothing on `IUnitOfWork`: the method knows the session, which is in the
  same assembly. After that check it calls `ResetAsync` once before the first item, as it does after each one, so that no item
  works on an entity tracked before the list. The remarks of the method say that entities the caller has loaded are detached.
- Delete `DbContextEachInTransactionExtensions.cs`, `UnenforcedLocksOptionsExtension.cs`, `SqlSessionOptionsExtension` (its only
  reader is gone), the `InternalsVisibleTo` of `Elarion.Sql` for the adapter, and in `DbContextLockExtensions.cs` the advisory
  methods. `LockRowAsync`, `LockRowsAsync` and `RowLockOptions` stay, and so does the ambient `TransactionScope` a row lock
  accepts on PostgreSQL: ADR-0303 does not remove it. The remarks of the class refer to the deleted methods in four places,
  which breaks the build (`CS1574`).
- Tests: `SqlSessionDbContextIntegrationTests` gets the cases of FR-001 to FR-004, `SqlRunEachInTransactionTests` both
  halves of FR-005, the second with a row another connection changed after the list was read, `BulkMechanismTests` FR-006.
  `RunEachInTransactionIntegrationTests` moves to the unit of work. `DbContextLockIntegrationTests` begins on `IUnitOfWork`;
  `DbContextLockSqliteTests` loses the unenforced cases. Tests that call `EnsureCreated` or begin on an enlisted context use a
  context built by hand (`PostgreSqlSchemaCommandTests`, `MigrationPlanEntityFrameworkTests`, `EntityFrameworkSchemaDriftTests`,
  `TenantScopingIntegrationTests`, `PrincipalDirectoryIntegrationTests`, `ResourceGrantSharingIntegrationTests`,
  `InMemoryIntegrationEventSessionTests`).

### 3. The in-process bus without EF Core

- `Elarion.Messaging.InMemory`: delete `EventDispatchInterceptors.cs`, `EventDispatchOptionsConfiguration.cs`, the four
  registrations with `<TContext>`, the half of `EventDispatchScope` that follows a context (`ContextTransaction…`,
  `_contextSavepoints`, `FlushSynchronously`), `EventDispatchPump.EnqueueSynchronously`, and the package reference.
- Tests: `EventDispatchInterceptorTests` goes; `EventDispatchScopeTests` and `InMemoryEventBusTests` open a session transaction
  instead; `IntegrationEventTransactionTests` runs with the context on the session. FR-011 and SC-001:
  `Packaging/HostWithoutEntityFrameworkTests` walks the assembly references from every package outside the adapter and finds no
  EF Core among them.

### 4. Identity leaves EF Core

- **First**, before the model goes: write its create script for PostgreSQL to
  `tests/Elarion.Tests/Identity/ef-core-identity.sql`. The model has not changed since 0.5.2, so one file is enough.
  `PostgreSqlIdentityMigrationTests` then builds "a database Elarion's EF Core model made" from that file (FR-012). Write the
  other shapes the model can make as well, since nothing can make them later: `string` and `int` keys, a schema with a prefix,
  and `SnakeCase = false`. Today's tests take over `Guid` keys from this model and stock tables from Microsoft's
  `IdentityDbContext`, which stays available.
- Delete `Elarion.EntityFrameworkCore.Identity`, its generator, `Elarion.AspNetCore.Identity`, and the tests
  `IdentityModelTests`, `ElarionIdentityGeneratorTests`, `IdentityPeopleDirectoryTests`. `PeopleDirectoryContract` stays for the
  session's directory. `PrincipalDirectoryIntegrationTests` gets a directory of its own, because the LINQ row rules it tests
  stay. It is the code the page on resource authorization shows from now on: Elarion ships no `IPrincipalDirectory<TKey>` any
  more, so an application writes one over its mapping of roles and claims.
- `ElarionIdentityRegistrationTests` and `IdentitySignInCheckTests`: Microsoft's stores on `AddElarionIdentity<TUser, TRole>()`
  with a context on the session (FR-013). An application that keeps its accounts there needs the mapping of the seven tables,
  with the names the deleted model gave them. The test holds it as one method, compares it with `ef-core-identity.sql`, and the
  adapter's page prints it.
- `Directory.Packages.props`: `Microsoft.AspNetCore.Identity.EntityFrameworkCore` stays for the tests.
- The changelog entry starts with the trap: the seven tables leave the model, so the next `dotnet ef migrations add` would write
  `DropTable` for the accounts. An application ends EF Core's migrations in the same step (slice 7, step 4), or keeps the
  entities mapped by itself.

### 5. Change capture, Designer files, string arrays

- Delete `Elarion.Auditing.EntityFrameworkCore` with its public `IAuditChangeContributor`, `AuditedAttribute`,
  `AuditIgnoreAttribute`, `EfCoreAuditChangeCaptureTests`. `IAuditScope.AddChange` stays as it is.
- Delete `Elarion.EntityFrameworkCore.Design`, `MigrationDesignerSnapshotAnalyzer`, `MigrationModelReadAnalyzer`, their tests,
  and the reference to `Microsoft.EntityFrameworkCore.Design` in `Directory.Packages.props` unless a test still needs it. The
  three `ELEFC` numbers are not used again. [Spec 0009](0009-migration-designer-files.md) gets `status: deprecated`, and
  ADR-0134 becomes `Deprecated`.
- Delete `ElarionValueComparers`, `ElarionPropertyBuilderExtensions`, `ElarionEntityFrameworkCoreJsonContext` and
  `ElarionValueComparersTests`.

### 6. The LINQ contracts move to the adapter

- Out of `Elarion.Abstractions`: `QueryAuthorizers`, `QueryAuthorizerExtensions`, `QuerySets`,
  `QueryableAuthorizationExtensions`, `IQueryAuthorizer`, `IPrincipalQueryAuthorizer`, `IPrincipalDirectory`,
  `PrincipalDirectoryExtensions`, `ITenantScoped<TTenantId>`, and `InverseAuthorizerAnalyzer` out of its generators.
  `[ResourceFilter]`, `IPermissionGrants` and `IResourceAuthorizer` stay: both sides use them.
- Out of `Elarion`: `Expressions/*`. Out of `Elarion.Paging`: `SortMap<T>`, `SortMapBuilder`, `SortKeySelector`,
  `IKeysetDefinition`, `KeysetEntry`, `KeysetAttribute`. `SortKeySet`, the grammar and the cursor stay. `SortMapBuilder` calls
  the internal `SortKeyFamily.CheckPrefix`; it repeats those lines, as `SqlSortMap` does.
- The namespaces follow the package: `Elarion.EntityFrameworkCore.Authorization`, `.Expressions` and `.MultiTenancy`. The sort
  maps, the null order and the keyset types keep `Elarion.Paging`, where the paging calls of the adapter already are.
- `UnexpandedRuleInterceptor` finds a forgotten `Expand()` by the namespace of the rules. It is taken from the type, not written as
  a string, so it follows the types.
- These stay outside the adapter and know EF Core by name only: `EntityWriterAnalyzer` (`[WrittenBy]`, which covers the
  session's writes too), `ServiceLifetimeKnowledge`, `ELTX009`, and `IModelScriptGenerator` and `IModelSchemaDescriber` of
  `Elarion.Migrations`, which the adapter implements.
- A test reads the public properties of `ResourceFilterAttribute`, the one attribute both sides read once `[Keyset]` has moved,
  and fails for one that the adapter's generator neither implements nor refuses with a diagnostic (FR-010).
- Check 12 gets its second half: `IQueryable`, `Expression<` and `System.Linq.Expressions` in `src/`, outside the projects of
  `EF_CORE` and the generators, with comments and strings blanked as check 11 does. No file needs an exception today.

### 7. The adapter's page and the page about moving

`docs/capabilities/entity-framework.mdx` opens with the list as a table: feature, how on a context, how on the session. The EF
Core halves of the tabs that slice 8 removes and that describe a kept feature (pages of a query, tenant scoping, protected
columns, row locks) become its sections; row rules get a page of their own (slice 8). One section is new: Microsoft's stores,
with the mapping of the seven account tables.

`docs/capabilities/moving-from-ef-core.mdx` is new, in `meta.json` after `entity-framework`. It has two parts, because an
application that comes from 0.5.2 finds nothing of the old side in the new version, and no release has both: the first part is
one change and one deployment, the second goes at the application's own pace. A deployed database and a new one both work after
part one, and again after every step of part two. Inside part one a new database works only once step 4 is done; the page says so.

**What holds while both sides exist** comes first. One unit of work, one connection. A session statement does not see unsaved
changes: call `SaveChangesAsync` before it. A tracked entity does not see what the session wrote: read it again. One side writes
a table at a time. A context begins no transaction.

**Part one, the upgrade:**

1. **Before it.** Deploy the last version on the old release everywhere, so that every database has run every EF Core migration.
   An application with slim Designer files that will still add EF Core migrations restores the newest one now:
   `ElarionNewestMigrationDesignerFromSnapshot=false` and one more `migrations add`. Without the package nothing refuses `dotnet
   ef migrations remove` twice in a row, which empties the model snapshot; the page says so.
2. **Put the context on the session**, before anything else is replaced. `UsePostgreSql` or `UseSqlite`, then `UseDbContext`. A
   context left on `AddDbContext` compiles with the replacements of step 3 and loses rows and events without an error.
3. **Replace what is gone.** A table: `BeginTransactionAsync`, `RunEachInTransactionAsync`, advisory locks, the bus
   registration, change capture, `MigrateAsync`, string arrays (with the `UPDATE … SET tags = '[]' WHERE tags = ''` for SQLite).
4. **End EF Core's migrations and move the accounts, in one step.** Make the two account types records, register the stores of
   the session, remove the Identity entities from the model. With the EF Core migrations still in the plan, `db dump --adopted`
   writes the baseline script (slice 9). Then remove `AddEntityFrameworkMigrations`, the migrations and the model snapshot. Run
   `db snapshot` and commit it: from here `db status` holds the model against the schema, and `db status` on a copy of the
   deployed database shows what the baseline script lacks. Tests that called `EnsureCreated` now run the plan. An entity that
   refers to a user maps `users` itself with `ExcludeFromMigrations()`. Tables named `AspNet*`, a schema or a prefix: the table
   in `identity` says what to set, and that a rename is no rolling change. On SQLite the accounts stay on EF Core, with the
   mapping of the adapter's page.

**Part two, table by table:**

5. **Move a table.** Put `[SqlRecord]` on a new type or on the entity itself, with the names the database has (quoted where EF
   Core gave them capitals). An entity with a `[ResourceFilter]` needs a new type with a filter class of its own and the same
   `ResourceTypeName`: on the entity itself, `[SqlRecord]` ends its rule on EF Core while its readers still need it. Move the
   writers first, then the readers, then delete the entity. One table shows the counterparts (concurrency token and
   `[SqlVersion]`, tenant scoping, row rules, enum text, protected columns, pages, bulk verbs), a second what needs a script
   first:

   | In the old table | Before it moves |
   |---|---|
   | A `[Flags]` enum as text | Rewrite the column to numbers and map it as a number on EF Core too. On SQLite the session reads the text as `None` without an error |
   | A version of its own that is a `Guid` or `byte[]` | Add an `int` or `long` column for `[SqlVersion]` (`ELSQL015`); `xmin` and numbers move as they are |
   | `DateTimeOffset` on SQLite with other offsets than UTC | Rewrite the column to UTC; the two sides compare its text |

   A third table, **What EF Core did for you and the session does not**, comes before the first read or write moves:

   | On the context | On the session |
   |---|---|
   | A query filter of the application (`HasQueryFilter`) hides archived rows from every query | A statement says what it returns; a moved read without the condition returns the archived rows |
   | A `SaveChanges` interceptor stamps a row or turns a deletion into an update | It does not run; a moved delete deletes |
   | Tenant scoping holds for every query | It holds for generated statements. A fixed-text statement that forgets the tenant gets the warning `ELSQL068`. On PostgreSQL, call `EnforceTenantRows()` before the first read of a scoped table moves; SQLite has nothing behind the warning |
   | A `Shared` rule names its `ResourceTypeName` | Without the name it is the type's full name, and the shares recorded under the old name are not found |

6. **Remove the context.** The packages and `UseDbContext`; drop `__EFMigrationsHistory` in a script.

`MovingFromEfCoreTests` (PostgreSQL) carries the steps out on a database that EF Core migrations made and checks SC-002. Carrying
them out showed two things this plan did not have. An application that still called `MigrateAsync` has no history of the plan, so the
baseline script would run on its full databases: step 1 puts the EF Core migrations into the plan on the old release first, and `db
baseline` helps a database that missed it. And `db status` failed on an entity that maps `users` in part, so of a table excluded from
the migrations it compares the mapped columns only (`SchemaTable.MappedInPart`, amendment of ADR-0192).

### 8. One example per page

- Every `<DataAccessTabs>` becomes the content of its first tab. `website/components/data-access-tabs.tsx` and its entry in
  `mdx.tsx` go.
- Check 12 gets its third part: a C# block with `DbContext` in a published page fails unless the page is on a list with a
  reason. Any number of blocks: `entity-framework`, `moving-from-ef-core`, `row-rules-on-ef-core`, `bulk-operations`,
  `migrations` (`--from-dbcontext`, the drift test), `concepts/rules`. A fixed number: `protected-columns` one (a key ring in
  Microsoft's own context), `sql-mapping` one (the benchmark against EF Core). Prose may name EF Core and link the adapter's
  page.
- `docs/concepts/resource-authorization.mdx` is a move, not a choice of tabs. Outside its tabs it has four such blocks and about
  55 lines on LINQ: `QuerySets`, `Via`, composing filters, who may see a record, the principal directory. They go to a new page,
  `docs/capabilities/row-rules-on-ef-core.mdx`, one of the pages of features only the adapter has.
- `docs/concepts/modules.mdx`, "A packaged module's EF Core context", goes to the adapter's page.

### 9. A baseline script without the tables a stream creates

An application whose own steps created a table that a stream of the framework creates today cannot make a new database (see
"What was tried"). This concerns the accounts, and every store whose table EF Core migrations created before it had a stream,
such as the settings. It is so on today's `main`, without anything this plan removes.

- `db dump --adopted` in `Elarion.Migrations/Commands/ElarionCommands.cs`, for the application's stream only. It repeats what a
  deployed database went through on a first throwaway database: the plan without the framework's streams (those with a name and
  no schema), then the whole plan. On a second one it runs those streams alone, and the tables it finds there are theirs. The
  dump of the first leaves those tables out, and begins with an `ALTER TABLE … ADD COLUMN` for each column only the first has. The
  command names the columns (`SchemaDumpOptions.AddedColumns`), and the provider writes them from the catalog of the first
  database, with their type, default, nullability and comment, because `pg_dump` writes a table whole or not at all.
  The command prints the tables it left out, and says that indexes and constraints of the application's own on them have to be
  written by hand, since a schema snapshot holds the unique ones only. `--database` with it is a usage error, because it needs
  two.
- `db dump` and `db snapshot` refuse a `--database` that has a history table of the plan with rows. The page asks for an empty
  one; today the command writes an empty script and exits with 0.
- An application whose later scripts refer to a table that only a stream creates cannot use the option, because its steps do not
  run without the stream. The page keeps the way by hand, `pg_dump` with `--exclude-table`.
- A stream that the application's own scripts call must stay in the first run. None exists today. Whoever adds one, such as the
  stream of the planned search with a function for the application's scripts, changes `RunWithoutStreamsBesideAsync` so that it
  keeps the stream, and leaves the stream's functions out of the script. The dump leaves out tables only.
- Tests: a settings table with an own column, created by the application's first step. The new database has the tables and
  columns of the deployed one, `db status` finds no drift, and a second run of the plan has nothing to do. On PostgreSQL the
  same with the accounts, a foreign key to `users`, and tables that `AspNetTables = Rename` renames.

## Texts

First part, with slice 1. These say today that EF Core is the default or an equal:

| File | Edit |
|---|---|
| `AGENTS.md`, architecture boundaries | "EF packages own … two host tiers" becomes the rule: the session is the way to data, EF Core is an adapter with a closed list (ADR-0303), an extension needs a decision record. The sentence that Identity's model stays in `Elarion.EntityFrameworkCore.Identity` goes. |
| `.github/instructions/framework.instructions.md` | "Choose a host tier deliberately" becomes the same rule with the migration plan; "Application handlers inject the concrete `DbContext`" becomes "inject `ISqlSession`; an application on EF Core injects its context; no repository on either"; the lines on `Guid` keys and bulk verbs say that they are about the adapter. |
| `.github/instructions/docs.instructions.md` | "Elarion.Sql comes first … both paths" becomes "Pages show the session"; the list of pages that may show a context. With slice 8. |
| `.github/instructions/tests.instructions.md` | The database rule speaks of the session first; EF Core InMemory stays forbidden. |
| `.github/instructions/generators.instructions.md` | "existing Elarion/EF manifests": no new content in the EF one. |
| `.github/ISSUE_TEMPLATE/bug_report.yml` | Add `Elarion.Sql` to the packages. |
| `GLOSSARY.md` | "Host tier" goes. New: **EF Core adapter**. "EF tier" becomes "EF Core adapter" (entries at SQL record, Tenant column, Bulk insert, Bulk upsert, Archived, Sort map). "SQL tier" stays as the name of `Elarion.Sql` with its providers. With slice 5: "Designer file" goes. |
| `docs/architecture.md` | "Persistence, two host tiers" becomes "Persistence": the session, the plan, the adapter. |
| `README.md` | The rows "Data access with EF Core" and "Migration plan for EF hosts" become one, "An application on EF Core", with a link to the page about moving. |
| `CONTRIBUTING.md` | "EF Core packages own only EF-specific marker APIs" becomes "are a closed list (ADR-0303)". |
| `.agents/skills/elarion/SKILL.md` | "Inject the session or the concrete `DbContext`" becomes the session, with one paragraph for an application on EF Core that links the two pages; the lines on locks use `ISqlSession`; the sentence on `[GenerateElarionIdentity]` and the one on `[Audited]` go; the query authorizers are named as the adapter's. |
| `samples/EdgeTelemetry/README.md`, `EdgeTelemetry.Api.csproj` | "Billing is the layered EF host" and "if you can use EF Core, use EF Core" are wrong and go. The sample shows Native AOT, not another tier. |
| `samples/Billing/README.md` | The sentence on `UseDbContext` links the page about moving. |
| `src/**/*.cs` | XML comments that say "EF tier" or "both tiers": `IUnitOfWork`, `ConcurrencyFailureKind`, `ISqlSession`, `SqlSortMap`, `SqlPagingExtensions`, `IMigrationRunner`, `InMemoryUnitOfWork`, `BulkReadBack`, `ProtectedValue`, `IdempotencyDecorator`, `OperationSchemaExporter`. |
| `docs/consolidation.md`, `docs/sql-tier.md` | Section 1 is decided: a note at its start, as ADR-0303 has one now. |

Second part, with slices 2 to 5, each in the pull request that changes the behavior:

| File | Edit |
|---|---|
| `CHANGELOG.md`, Unreleased | The section opens with the way for an application on EF Core: 0.5.2 has none of the replacements, so the upgrade is part one of the page about moving, in one change. The link comes with slice 7. Then one entry per removed feature with the replacement of ADR-0303, point 3. The entries on `RunEachInTransactionAsync` and on the event bus begin with the condition: put the context on the session first, or rows are lost without an error |
| `src/Elarion.Abstractions/Pipeline/NoTransactionAttribute.cs` | "open a transaction itself (`db.Database.BeginTransactionAsync`, or …)" names `IUnitOfWork.BeginAsync` only. With slice 2 |
| `src/Elarion.Sql/EachInTransaction.cs`, `EachInTransactionResult.cs`, `UnitOfWorkEachInTransactionExtensions.cs` | The remarks on the context's own method go. With slice 2 |
| `src/Elarion/Auditing/AuditingServiceCollectionExtensions.cs`, `src/Elarion.Auditing.PostgreSql` (registration, package description) | `AddElarionAuditChangeCapture` goes. With slice 5 |
| `docs/concepts/persistence-and-transactions.mdx` | "What enlists, and how": a begin is refused. The paragraph on a context that is not on the session says only that Elarion does not see it. The section on `RunEachInTransactionAsync` shows the unit of work. |
| `docs/capabilities/coordination.mdx` | Advisory locks on the session only; `UseUnenforcedElarionLocks` goes |
| `docs/capabilities/events/backends.mdx`, `events/consuming-events.mdx` | The registration with a context goes |
| `docs/capabilities/identity.mdx`, `people-directory.mdx`, `proxy-identity.mdx`, `open-sign-ins.mdx`, `docs/concepts/authorization.mdx`, `docs/concepts/resource-authorization.mdx`, `docs/why-elarion.mdx` | Accounts are on the session. An application that keeps Microsoft's stores finds them on the adapter's page. "Moving from EF Core" in `identity` no longer says to delete `DropTable` from the next EF Core migration, since that step ends those migrations; it links the page about moving |
| `docs/concepts/auditing.mdx`, `docs/tutorial/features.mdx` | Change capture goes; `AddChange` is the way |
| `docs/capabilities/entity-framework.mdx` | The sections on Designer files, Identity, string arrays and change capture go |
| `docs/capabilities/migrations.mdx`, `docs/reference/commands.mdx`, `entity-framework.mdx` ("The framework's tables") | `db dump --adopted`, and that a new database fails while the application's own steps create a table a stream creates too. With slice 9 |
| `docs/reference/packages.mdx`, `attributes.mdx`, `diagnostics.mdx`, `conventions.mdx`, `commands.mdx`, `troubleshooting.mdx` | Rows of the removed packages, attributes, `ELIDN001`, `ELEFC003` to `ELEFC005`, the generic bus method, the build properties |

Third part, with slices 7 and 8:

| File | Edit |
|---|---|
| The 36 pages with `<DataAccessTabs>`. docs `index`; capabilities `archive-restore`, `blob-storage`, `blob-uploads`, `bulk-operations`, `caching`, `calendars`, `carddav`, `contacts`, `coordination`, `identity`, `multi-tenancy`, `open-sign-ins`, `pagination`, `people-directory`, `postgres-extensions`, `protected-columns`, `spreadsheets`, `time-series`, `web-push`; capabilities/connections `client-commands`; capabilities/events `backends`, `client-events`, `consuming-events`; capabilities/transports `http-endpoints`, `server-streaming`; concepts `auditing`, `authorization`, `handlers`, `idempotency`, `persistence-and-transactions`, `polymorphic-references`, `previewable-commands`, `resource-authorization`, `results-and-errors`, `validation` | The first tab stays |
| `docs/index.mdx` | "NativeAOT-friendly SQL (Elarion.Sql) or EF Core" becomes "SQL on the database you have" |
| `docs/getting-started/{installation,project-structure,quickstart}.mdx`, `docs/tutorial/index.mdx`, `docs/concepts/{solution-structure,modules}.mdx` | The callouts "With EF Core instead" become one link to the page about moving |
| `docs/capabilities/{migrations,data-rate-shaping,archive-restore,protected-columns,tenant-stores,sql-mapping}.mdx` | "both host tiers" and "EF tier"; `migrations` links the page about moving from "Leaving EF Core migrations" |
| `docs/capabilities/{index,hosting}.mdx`, `docs/why-elarion.mdx` | The adapter is named once, behind the session |
| `website/app/(home)/page.tsx`, lines 332, 338, 354, 367; `philosophy/page.tsx`, line 253 | Row rules, accounts and bulk writes in terms of the session; the tile "EF Core wiring" goes |

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001 to FR-004 | `SqlSessionDbContextIntegrationTests.Spec0152_FR00n_…` on PostgreSQL; `EnsureCreated` and `MigrateAsync` on SQLite |
| FR-005 | `SqlRunEachInTransactionTests.Spec0152_FR005_…` |
| FR-006 | `BulkMechanismTests.Spec0152_FR006_…`, with and without a unit of work |
| FR-007 | `InMemoryIntegrationEventSessionTests.Spec0152_FR007_…` |
| FR-008 | the tests of the kept features, unchanged in what they expect |
| FR-009 | `AdapterSurfaceTests` for the adapter's assemblies. `[Audited]`, the bus registrations, the diagnostics and the MSBuild properties are in other places: each pull request searches `src/`, `docs/` and `samples/` for every name it removes, and only records, specs and the changelog may still have it |
| FR-017, FR-018 | `AdapterSurfaceTests` |
| FR-010 | `ResourceFilterGeneratorTests.Spec0152_FR010_…` |
| FR-011, SC-001 | `HostWithoutEntityFrameworkTests`; once by hand, `dotnet publish` of a host with the bus |
| FR-012 | `PostgreSqlIdentityMigrationTests.Spec0152_FR012_…` |
| FR-013 | `ElarionIdentityRegistrationTests.Spec0152_FR013_…`, with the mapping the adapter's page prints |
| FR-014 to FR-016, FR-018 | `tools/tests/test_check_repo.py` |
| FR-019, FR-020, FR-022 | check 12 and review |
| FR-021, SC-002 | `MovingFromEfCoreTests`: after part one, and after **each** step of part two, it migrates the deployed database, creates a new one, and compares the two. The application has an own column on `users`, an entity that refers to a user, and a settings table its EF Core migrations created |
| FR-023 | `SchemaCommandScenarios.Spec0152_FR023_…`, run by `SqliteSchemaCommandTests` and `PostgreSqlSchemaCommandTests` |

## What this needs from other topics

- **Packages.** The adapter needs `Microsoft.EntityFrameworkCore.Relational` and nothing of a database provider. The bulk verbs
  need the Npgsql provider and no Elarion package, so they cannot join it. The migrations part needs `Elarion.Migrations`. The
  in-process bus has no foreign dependency after slice 3. Slice 6 moves types between packages and should be done together with
  the cut. The package map (ADR-0305) puts the adapter, its unit of work, migrations and authorization into
  `Elarion.EntityFrameworkCore`, leaves the bulk verbs apart, and moves `ISqlSessionParticipant` to the assembly
  `Elarion.Abstractions`; `PendingChanges` goes with it.
- **Order with the package cut** (its design, 2026-12-28): none. The core's public surface is not recorded before 1.0, so slice
  6 can land whenever it is ready. No package gives another access to its internals, so slice 2 removes the `InternalsVisibleTo`
  of `Elarion.Sql` for the adapter, whatever still uses it.
- **Search.** Its page shows the session only (FR-019), without a tab for EF Core.
- **Contracts.** The types of slice 6 and the two audit attributes leave `Elarion.Abstractions`.
- **EF Core 11.** After slices 4 and 5 the port concerns the adapter, the migrations part and the bulk verbs. Nothing uses EF
  Core's internal design API any more.
