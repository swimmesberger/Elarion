---
type: Plan
title: "Plan for spec 0052: a module's EF Core context takes its provider from the host"
description: "How UseDbContextProvider, the provider-less AddElarionDbContext and UseDbContext overloads, the start check and the SQLite schema prefix are built in Elarion.EntityFrameworkCore.UnitOfWork, and where they are tested on PostgreSQL and SQLite."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Plan for spec 0052: a module's EF Core context takes its provider from the host

Spec: [0052-module-ef-provider.md](0052-module-ef-provider.md). Decision:
[ADR-0203](../docs/decisions/0203-a-module-s-ef-core-context-takes-its-provider-from-the-host.md).

## Where it lives

Everything is in `Elarion.EntityFrameworkCore.UnitOfWork`, which already references EF Core Relational and no provider.
`Elarion`, `Elarion.Abstractions`, `Elarion.Sql.PostgreSql` and `Elarion.Sql.Sqlite` do not change (FR-012; the SQL
packages stay EF-free for the NativeAOT tier).

## Public surface

- `DbContextServiceCollectionExtensions`
  - `AddElarionDbContextProvider(this IServiceCollection, Action<DbContextOptionsBuilder, DbConnection> configure)`:
    registers a singleton `HostDbContextProvider` (internal, holds the delegate). A second registration throws (FR-003).
  - `AddElarionDbContext<TContext>(this IServiceCollection, Action<DbContextOptionsBuilder>? configure = null)`: the
    host-provider overload (FR-004). With a lambda of one parameter or none, overload resolution cannot confuse it with
    the existing `(options, connection)` overload.
  - The existing overload is refactored onto a shared private `Register<TContext>(services, Action<IServiceProvider,
    DbContextOptionsBuilder, DbConnection>, bool hostProvider)` so enlistment, the replay interceptor, the role
    interceptors and `SqlSessionOptionsExtension` stay one code path (FR-005, FR-006).
- `DbContextElarionBuilderExtensions`
  - `UseDbContextProvider(this IElarionBuilder, Action<DbContextOptionsBuilder, DbConnection>)`: checks
    `elarion.Database is { IsSql: true }` (FR-002), then calls `AddElarionDbContextProvider`.
  - `UseDbContext<TContext>(this IElarionBuilder, Action<DbContextOptionsBuilder>? configure = null)`: same check as
    today's `UseDbContext`, then the host-provider `AddElarionDbContext`.

## Applying the host's provider

In the `AddDbContext` options callback of a host-provider context:

1. `sp.GetService<HostDbContextProvider>()`; when missing, throw the FR-008 sentence naming `typeof(TContext).Name`
   and `AddElarionDbContextProvider`.
2. Call the host's delegate with the options builder and the session's connection, then the context's `configure`.
3. Add `HostProviderOptionsExtension` (internal `IDbContextOptionsExtension`, not a database provider). Its
   `ApplyServices` registers an `IConventionSetPlugin` that adds `SqliteSchemaPrefixConvention`. Its info returns a
   constant service-provider hash, so all host-provider contexts share EF Core's internal provider per database
   provider, and contexts with a provider delegate keep theirs (FR-006).

`SqliteSchemaPrefixConvention` is an `IModelFinalizingConvention`. It does nothing unless the context's
`IDatabaseProvider.Name` is `Microsoft.EntityFrameworkCore.Sqlite` (compared as a string, no reference to the SQLite
provider). On SQLite it first reads every entity type's table and view name with its effective schema (the explicit
schema or the model's default schema), then clears the model's default schema and sets each mapped name to
`{schema}_{name}` with a `null` schema (FR-009). Types without a schema are left alone; TPH derived types share the
root's table and get the same name. PostgreSQL leaves the model untouched (FR-010). No naming convention is added
(FR-011).

Step 0 of the implementation is a test that confirms what EF Core 10's SQLite provider does today with a schema in the
model (it ignores it in the SQL it writes), so the convention's test fails before it exists.

## The start check

The host-provider overload also adds a singleton instance `HostProvidedDbContext(Type ContextType)` per context.
`EntityFrameworkUnitOfWorkPackageDefaults : IElarionPackageDefaults`, announced with
`[assembly: AssemblyMetadata("Elarion.Manifest.PackageDefaults.v1", …)]`, registers one `CheckAtStart` that returns
the FR-007 sentence when a `HostProvidedDbContext` is registered and `HostDbContextProvider` is not, naming every such
context. The check reads the built provider and touches no database (ADR-0152).

## Tests (`tests/Elarion.Tests`)

In `EntityFrameworkCore/HostProvider/`, named after the spec's acceptance scenarios:

- `HostDbContextProviderTests`, one subclass per database: PostgreSQL (Testcontainers, a fixture that creates the
  module's schemas as its scripts would) and SQLite (a temporary file with `time_tracking_entries`, `catalog_tags`, and
  `entries` for EF Core's own name). A context registered with `AddElarionDbContext<T>(options => options.AddInterceptors(…))`
  and the host's provider commits with the session and rolls back with it, together with a session write (P1); a table in an
  explicit schema maps like one in the default schema, a table without one keeps its name (P2); a context with its own
  provider delegate never calls the host's delegate (a counting delegate) and on SQLite writes EF Core's own name,
  which also shows that EF Core's SQLite provider leaves the schema out (P2). The SQLite subclass also resolves a
  context without a provider (FR-008) and names the provider twice (FR-003).
- `HostDbContextProviderCompositionTests`, through `ElarionComposition.Compose` and the package default: a host without
  the provider refuses to start, one with it starts, `UseDbContextProvider` before the database and twice throw (P1),
  and `UseDbContext<T>()` saves through the host's provider (P3).

The module's own options are an interceptor, not a naming convention: interceptors are not part of EF Core's internal
service provider, and EF Core throws once a process has built more than twenty of those (`ManyServiceProvidersCreatedWarning`),
so every new options shape in the test assembly spends from one budget. The tests add two: each provider with the host's
extension.

FR-005's role interceptors and replay interceptor are attached on the one registration path both overloads share, so
the existing session and module-boundary tests cover them; the commit and rollback scenarios run on both databases.

## Documentation and other files

- `docs/capabilities/entity-framework.mdx`, "Registering the context": the host's provider first, the delegate
  overload second; the SQLite schema prefix.
- `docs/concepts/modules.mdx`: a packaged module's context takes the host's provider; the host's one line.
- `GLOSSARY.md`: no new term ("EF Core provider" is EF Core's own).
- `CHANGELOG.md`: Added (`UseDbContextProvider`, `AddElarionDbContextProvider`, the provider-less overloads, the SQLite
  prefix for host-provider contexts).
- The `elarion-module` template has no EF Core variant (its module uses the SQL tier), so it does not change.
- ADR-0203, its index entry and a `docs/log.md` entry.
