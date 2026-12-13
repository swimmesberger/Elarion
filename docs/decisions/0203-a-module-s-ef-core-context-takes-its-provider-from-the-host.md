---
type: Architecture Decision Record
title: "ADR-0203: A module's EF Core context takes its provider from the host"
description: "The host names the EF Core provider once with UseDbContextProvider; AddElarionDbContext<T>() and UseDbContext<T>() without a provider delegate create the context with it on the SQL session and, on SQLite, prefix a schema to the table name; the delegate overload keeps choosing its own provider; a host that composes such a context without a provider refuses to start; provider packages, detection on reference and the host's naming convention rejected."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# ADR-0203: A module's EF Core context takes its provider from the host

- Status: Accepted
- Date: 2026-12-13
- Related: [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session a context enlists in),
  [ADR-0143](0143-module-migration-streams.md) (a module's schema and its prefix on SQLite),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition entry and its checks),
  [packaged modules](../packaged-modules.md) section 5, [spec 0052](../../specs/0052-module-ef-provider.md)

## Context

`AddElarionDbContext<T>((options, connection) => options.UseNpgsql(connection))` creates a context on the scope's SQL
session; the delegate chooses the EF Core provider, because Elarion references none. For the application's own context
that is the right place: the host knows its database. A packaged module that keeps its data in an EF Core context has
to register its context in its own `ConfigureServices`, so it chooses the provider too: it references the PostgreSQL
provider package, and a host on SQLite cannot compose it, although that host has named its database (`UseSqlite`) and
holds the SQLite provider. A trial that moved a real gateway into a packaged module hit exactly this.

The module's `ConfigureServices` receives the service collection, not the composition, and the provider is only
needed when a context is created, from the scope's provider.

## Decision

**The host names the EF Core provider once, beside its database, and a context registered without a provider choice
is created with it.**

1. `UseDbContextProvider((options, connection) => options.UseNpgsql(connection))` on the composition entry, and
   `AddElarionDbContextProvider` on the service collection, register the host's provider delegate. It needs a SQL
   database named first, and a host names it once.
2. `AddElarionDbContext<T>(Action<DbContextOptionsBuilder>? configure = null)` and `UseDbContext<T>(…)` register the
   context on the session as before, created with the host's delegate over the session's connection and then with
   `configure`, for options that do not depend on the database (a naming convention).
3. **On SQLite such a context maps a schema to a table-name prefix**, `time_tracking.entries` to
   `time_tracking_entries`, the name ADR-0143 gives a module's tables in its SQLite scripts. EF Core's SQLite provider
   ignores schemas, so without this a module's context would read `entries`. On PostgreSQL nothing changes.
4. **A context that passes `(options, connection) => …` keeps choosing its own provider**; the host's delegate is not
   called for it and its names are not prefixed, so every existing registration behaves as before. A module meant for
   one database, or one that needs provider options only it uses, keeps that overload.
5. **The host's naming convention does not reach a module's context.** A module's names are fixed by its own
   migrations; the module chooses its convention in `configure`.
6. A host that composes a context needing the host's provider and names none refuses to start with one sentence per
   gap (the package's default adds a start check); outside the composition entry, resolving the context throws.

All of it lives in `Elarion.EntityFrameworkCore.UnitOfWork`; core, Abstractions and the EF-free SQL packages do not
change.

## Consequences

- A packaged module with an EF Core context references `Elarion.EntityFrameworkCore.UnitOfWork` and no provider
  package, and composes on either database the host names, provided its migrations exist in that database's dialect.
  Shipping a module's scripts in two dialects is not solved here.
- A host that composes such a module adds one line. Forgetting it is a start-time message, not a failure at the first
  request.
- An application can use the same line for its own context, `UseDbContext<AppDbContext>()`. An application that moves
  a SQLite context with schemas in its model to the host's provider gets the prefix: its tables were created without
  it, so it keeps the delegate overload or renames them.
- The host's delegate is applied to every context that takes it, so a provider option in it (a plugin, a command
  timeout) reaches the modules' contexts too. That is the point for provider options, and the reason a naming
  convention belongs on the context, not in the host's delegate.

## Rejected alternatives

- **Provider packages, `Elarion.EntityFrameworkCore.PostgreSql` and `.Sqlite`, whose package default registers the
  provider when the host names that database.** Zero lines in the host, but two packages whose whole content is one
  call, a dependency on the third-party providers' release cadence, and a host that wants a provider option (a
  plugin, a timeout) still needs a way to say so, which is this decision's line.
- **Detecting the provider from the host's references**, by reflection or in the generated composition. Reflection
  breaks trimming and AOT; generation would make Elarion's generator write a third-party provider's API into the host,
  and it still cannot see provider options.
- **Applying the host's provider inside the delegate overload when the delegate configures none.** EF Core cannot
  tell "configured no provider" before the options are used, and two providers on one context fail only at run time.
  A separate overload says the intent in the signature.
- **Applying the host's naming convention to every context.** A module's table and column names are those of its
  migrations; a host's convention would rename them under the module.
- **A diagnostic for a module that passes a provider delegate.** A module meant for one database is legitimate, and a
  warning it must suppress is noise; the documentation and the template show the host's provider instead.
- **Leaving the SQLite schema to the module** (`ToTable` names per provider in its configurations). Every module would
  write the same branch, and ADR-0143 already fixed the prefix for the stream's history and the module's scripts.
