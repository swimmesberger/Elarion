---
type: Specification
title: "Spec 0052: a module's EF Core context takes its provider from the host"
description: "The host names the EF Core provider once, beside its database (`UseDbContextProvider`); a context registered without a provider choice (`AddElarionDbContext<T>()`, `UseDbContext<T>()`) is created with it on the SQL session, and on SQLite a schema becomes the prefix of its table names; a context that still chooses its own provider keeps it; a host that composes such a context without naming a provider refuses to start."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Spec 0052: a module's EF Core context takes its provider from the host

This spec changes how an EF Core context is registered on the SQL session, as
[Entity Framework Core](../docs/capabilities/entity-framework.mdx#registering-the-context) describes it today: every
registration passes a delegate that chooses the EF Core provider over the session's connection
(`(options, connection) => options.UseNpgsql(connection)`). The decision and its rejected alternatives are in
[ADR-0203](../docs/decisions/0203-a-module-s-ef-core-context-takes-its-provider-from-the-host.md). How it is built is in
the [plan](0052-module-ef-provider.plan.md).

## Intent

A packaged module that keeps its data in an EF Core context today registers it with
`AddElarionDbContext<T>((options, connection) => options.UseNpgsql(connection))`: the module chooses the database's EF
Core provider, references that provider's package, and cannot be composed by a host on another database, although the
host already named its database and holds the provider. With this change the host names the EF Core provider once in
the composition entry, beside the database (`UseDbContextProvider((options, connection) => options.UseNpgsql(connection))`),
and a module registers its context without one (`AddElarionDbContext<T>()`, or with a delegate for options that do not
depend on the database, such as a naming convention). The context is created with the host's provider on the scope's
SQL session and enlists as every context does. On SQLite, which has no schemas, a table the module maps into its
schema gets the name its migration scripts give it there, `{schema}_{table}` (ADR-0143). The names of a module's
tables stay the module's: the host's provider brings no naming convention to them. A context that still chooses its
own provider keeps doing so, and a host that composes a context needing the host's provider without naming one refuses
to start with a sentence that names the context and the fix.

## User scenarios

### Compose a module's context on the host's database (P1)

A packaged module registers its context without choosing a provider; hosts on PostgreSQL and on SQLite compose it.

- Given a module whose `ConfigureServices` calls `services.AddElarionDbContext<ModuleDbContext>()`, and a host that
  calls `UsePostgreSql(…)` and `UseDbContextProvider((options, connection) => options.UseNpgsql(connection))`, when a
  handler of the module saves an entity through the context, then the row is in the PostgreSQL database and commits
  with the scope's SQL session.
- Given the same module and a host that calls `UseSqlite(…)` and
  `UseDbContextProvider((options, connection) => options.UseSqlite(connection))`, when a handler saves an entity, then
  the row is in the SQLite database and commits with the scope's SQL session.
- Given a module that registers its context with options of its own, such as
  `services.AddElarionDbContext<ModuleDbContext>(options => options.UseSnakeCaseNamingConvention())` or an interceptor,
  when the host on either database creates the context, then the host's provider and the module's options both apply.
- Given a handler that writes through the module's context and through the session in one scope, when the session
  rolls back, then neither write is in the database.

### The host forgot the provider (P1)

A host composes a module whose context takes the host's provider, and names a database but no provider.

- Given a host that composes such a module and never calls `UseDbContextProvider`, when it starts, then it refuses to
  start with a sentence that names the context type and `UseDbContextProvider`.
- Given a service collection (outside the composition entry) with such a context and no provider, when the context is
  resolved, then an `InvalidOperationException` names the context type and `AddElarionDbContextProvider`.
- Given a host that calls `UseDbContextProvider` before it names a database, when it composes, then the call throws and
  names `UsePostgreSql` and `UseSqlite`.
- Given a host that calls `UseDbContextProvider` twice, when it composes, then the second call throws.

### A module's schema on SQLite (P2)

A module maps its entities into its schema (`HasDefaultSchema("time_tracking")` or `ToTable("entries", "time_tracking")`)
and ships SQLite scripts that create `time_tracking_entries`, as the migration stream's history is named on SQLite.

- Given such a context registered with the host's provider on a SQLite host, when it queries and saves, then it reads
  and writes the table `time_tracking_entries`.
- Given the same context on a PostgreSQL host, when it queries and saves, then it reads and writes
  `time_tracking.entries`.
- Given an entity mapped without a schema on a SQLite host, when the context saves it, then its table name is
  unchanged.

### A context that chooses its own provider (P2)

An application or a module that is meant for one database keeps passing a delegate that chooses the provider.

- Given `AddElarionDbContext<T>((options, connection) => options.UseNpgsql(connection))` on a host that also named a
  provider with `UseDbContextProvider`, when the context is created, then only the delegate's provider is configured
  and the host's delegate is not called for it.
- Given such a context on a SQLite host with a schema in its model, when it saves, then its table names are as EF Core
  maps them today (no `{schema}_` prefix).

### The application's own context (P3)

The application registers its own context with the host's provider, so it names the provider once for every context.

- Given a host with `UseDbContextProvider(…)` and `UseDbContext<AppDbContext>()`, when a handler saves through
  `AppDbContext`, then it commits with the session, as with `UseDbContext<AppDbContext>((options, connection) => …)`.

## Requirements

- **FR-001**: `Elarion.EntityFrameworkCore.UnitOfWork` MUST offer `UseDbContextProvider(Action<DbContextOptionsBuilder, DbConnection>)`
  on the composition entry and `AddElarionDbContextProvider(Action<DbContextOptionsBuilder, DbConnection>)` on the
  service collection, which name the EF Core provider for every context that does not choose one.
- **FR-002**: `UseDbContextProvider` MUST throw when the host has not named a SQL database before it, with a message
  that names `UsePostgreSql` and `UseSqlite`.
- **FR-003**: Naming the provider a second time, on the composition entry or on the service collection, MUST throw.
- **FR-004**: `AddElarionDbContext<TContext>(Action<DbContextOptionsBuilder>? configure = null)` and
  `UseDbContext<TContext>(Action<DbContextOptionsBuilder>? configure = null)` MUST register the context on the SQL
  session, created with the host's provider over the session's connection and then with `configure`.
- **FR-005**: A context registered with the host's provider MUST enlist in the SQL session as a context registered with
  a provider delegate does: it joins the session's transaction, its changes are saved before the session commits, the
  session's commits and rollbacks reach its transaction interceptors, and on a host that enforces module boundaries its
  commands run under the role of the code that runs them.
- **FR-006**: The overloads that take `Action<DbContextOptionsBuilder, DbConnection>` MUST keep their behaviour: the
  delegate chooses the provider, the host's provider delegate is not called for that context, and its table names are
  not changed.
- **FR-007**: A host that composes, through the composition entry, a context registered with the host's provider and
  names no provider MUST refuse to start with a sentence that names the context type and `UseDbContextProvider`.
- **FR-008**: Resolving a context registered with the host's provider from a service collection without a provider
  MUST throw an `InvalidOperationException` that names the context type and `AddElarionDbContextProvider`.
- **FR-009**: On SQLite, a context registered with the host's provider MUST map every table and view that its model
  places in a schema to the name `{schema}_{name}` without a schema.
- **FR-010**: On PostgreSQL, a context registered with the host's provider MUST keep the schemas and names its model
  declares.
- **FR-011**: The host's provider delegate MUST NOT change the names of a context's tables beyond what the delegate
  itself configures; Elarion MUST NOT apply a naming convention of its own to such a context.
- **FR-012**: `Elarion` and `Elarion.Abstractions` MUST NOT reference EF Core or an EF Core provider.
- **FR-013**: The published pages SHOULD show a packaged module registering its context with
  `AddElarionDbContext<T>()` and a host naming its provider with `UseDbContextProvider`.

## Success criteria

- **SC-001**: One packaged module, unchanged, composes into a PostgreSQL host and a SQLite host, and its handlers read
  and write its tables on both.
- **SC-002**: A packaged module that keeps its data in an EF Core context references no EF Core provider package.
- **SC-003**: A host that composes such a module without naming a provider learns the missing line from the message of
  its first start.
- **SC-004**: Every existing registration that passes a provider delegate behaves as before.

## Out of scope

- **A module's migration scripts per database.** A script is written in one dialect, and a module that should run on
  PostgreSQL and SQLite needs a way to ship both; that is a gap of the migration plan, not of the context.
- **The host's naming convention on a module's context.** A module's table and column names are fixed by its own
  migrations, so the module chooses its convention; the host's provider does not carry one to it.
- **Choosing the provider from the packages the host references.** No detection, by reflection or by generation, of
  `Npgsql.EntityFrameworkCore.PostgreSQL` or `Microsoft.EntityFrameworkCore.Sqlite`; the host names it in one line.
- **A diagnostic for a module that chooses its own provider.** A module meant for one database may keep doing so.
- **Provider options per context on top of the host's provider** (for example an Npgsql enum mapping only one module
  needs): such a context chooses its own provider.

## Decisions

- [ADR-0203](../docs/decisions/0203-a-module-s-ef-core-context-takes-its-provider-from-the-host.md): created by this
  spec.
- [ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md): the SQL session a context enlists in.
- [ADR-0143](../docs/decisions/0143-module-migration-streams.md): a module's schema, and its prefix on SQLite.
- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): the composition entry, its
  `Use…` options and its start checks.
