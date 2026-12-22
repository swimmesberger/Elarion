---
type: Architecture Decision Record
title: "ADR-0181: The module boundary stops accidental coupling"
description: "The module boundary, at build time and with EnforceModuleBoundaries in PostgreSQL, exists to stop one module from coupling to another's internals by accident, not to sandbox code that goes around the framework on purpose. Four measures close the edges where ordinary code went around it without noticing: a module's hosted services run as its module code; ELMOD028 warns on a connection or EF Core context a module's code opens past the SQL session; a host that enforces module boundaries warns at startup when its login is a superuser or bypasses row-level security; ELMOD029 warns on SECURITY DEFINER in a module's migration script. Warnings everywhere, never a refusal."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-09T12:00:00Z }
status: stable
---
# ADR-0181: The module boundary stops accidental coupling

- Status: Accepted (implemented 2026-12-09; amended by
  [ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md): measures 1 to 3 go with the
  role switch, measure 4 stays)
- Date: 2026-12-09
- Amends: [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (what is not covered)
- Related: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (read surfaces and the build-time checks),
  [ADR-0140](0140-the-module-model.md) (membership), [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the SQL
  session as the unit of work), [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier),
  [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

ADR-0171 checks at build time what a module reads of another module's schema, and ADR-0172 has PostgreSQL refuse a read
of a private table at run time: every path on which the framework runs a module's code takes on the module's role. ADR-0172
listed what it does not cover: a module's own `BackgroundService`, a connection opened straight from the data source, an
EF Core context not enlisted in the session, a `SECURITY DEFINER` function.

Those edges are of two kinds. Some are code that goes around the framework on purpose: a bulk tool that opens its own
connection, a function written to be a door between modules. Others are ordinary code that goes around it without the
author noticing: a hosted service that is part of a module by every rule the developer knows, a `DbContext` built with
`new` because that is how the EF Core documentation starts, a development login that happens to be the server's superuser.
The question was what the boundary is for, and so which edges it closes.

## Decision

**The boundary stops accidental coupling.** A module that comes to depend on another module's internals without anyone
deciding it is the failure the boundary exists to prevent: it is what makes a module impossible to change or to remove. It is
not a sandbox: code inside the application's process, with the application's credentials, can always reach what the
process can reach, and the framework does not try to stop code that goes around it on purpose. So the framework closes the
edges where ordinary code leaves the boundary without noticing, by covering the path where it can and by saying so where it
cannot, and it leaves the deliberate ones to review. Four measures:

1. **A module's hosted services run as its module code.** The generated registration of a module's `[Service]` that is an
   `IHostedService` or a `BackgroundService` hands the host the service through `ModuleHostedService.For` (in `Elarion`).
   While the host tracks module code it is a wrapper that enters the service's module code around `StartAsync`, `StopAsync`
   and the `IHostedLifecycleService` calls, without an async state machine, so the `ExecuteAsync` loop, an awaited
   continuation, a `Task.Run` and a timer it starts carry the module through the execution context. A `BackgroundService`
   is wrapped by a `BackgroundService` that hands the host the inner service's `ExecuteTask`, so the host still observes a
   failing loop and applies its exception behavior. Without tracking the host gets the service itself. A kernel hosted
   service runs as the application. A module switched off registers no services, so its hosted services do not run, as
   before. A hosted service the host registers by hand is not seen and enters its module by hand.
2. **`ELMOD028`: a connection past the session, a warning.** Code of a module (the membership rule of ADR-0140) that opens a
   connection past the SQL session is reported: `OpenConnection`, `OpenConnectionAsync`, `CreateConnection`,
   `CreateCommand` or `CreateBatch` on a `DbDataSource` (an `NpgsqlDataSource` included), `new NpgsqlConnection(…)`, and an EF
   Core context the session does not enlist. The rule for the context follows how a context enlists today:
   `AddElarionDbContext` registers it scoped, and the registration enlists it in the scope's session when the container
   creates it. A context the code injects or resolves is enlisted; one it constructs (`new AppDbContext(options)`) or gets
   from a factory (`IDbContextFactory<T>.CreateDbContext[Async]`, which Elarion never registers) is not, and is reported. A
   construction inside an `IDesignTimeDbContextFactory<T>`, which only the EF Core tools call, is not. Generated code and
   code in no module are not analyzed. The message points to the scope's session or context, a scheduled job, or a handler.
   It stays a warning under `TreatWarningsAsErrors` (`Elarion.targets` adds it to `WarningsNotAsErrors`): a deliberate
   connection is suppressed where it is opened, with a reason.
3. **A login that skips the roles, a startup warning.** With `EnforceModuleBoundaries()` on, a hosted check reads the
   login's `rolsuper` and `rolbypassrls` from `pg_roles`, beside the start, never holding it up, and logs a structured
   warning (`EventId` 1, `ModuleBoundaryLoginSkipsRoles`, in `Elarion.Sql.PostgreSql.ModuleBoundaryLoginCheck`) when either
   is set: the framework's paths take on the module roles even then, but a connection that takes on no role (one opened past
   the session) has the login's rights, which for a superuser are every module's tables, and row-level security does not
   apply to a login with `BYPASSRLS`. The message says how to fix it: a login without either attribute, with `CREATEROLE`
   for `db migrate`. A check that cannot connect logs at debug level and leaves the start alone. **Production warns too**:
   a superuser login is a deployment decision the framework cannot judge from the inside (a managed server's admin, a
   single-tenant appliance), and the roles hold for every framework path either way; refusing to start would turn a
   reporting gap into an outage.
4. **`ELMOD029`: `SECURITY DEFINER` in a module's migration script, a warning.** The lexical scan that finds a script's
   relations (`SqlRelationScanner`, behind `ELMOD020` to `ELMOD027`) also finds `SECURITY DEFINER`, case-insensitive,
   outside comments and string literals, in a migration script (`V…__`, `B…__`, `R__`) of a module. Such a routine runs with
   its owner's rights, the module's role, for every caller, and PostgreSQL grants `EXECUTE` to `PUBLIC` by default: a door
   in the boundary. Suppressed the normal way (`NoWarn`, or `dotnet_diagnostic.ELMOD029.severity` in a global analyzer
   config) when the door is intended; it stays a warning under `TreatWarningsAsErrors` too.

**`ModuleContractServiceDescriptor` keeps no `ImplementationType`.** `ServiceDescriptor.ImplementationType` has no
setter and no constructor that sets it beside a factory; setting it would need reflection on a private field, and code
that rebuilds a descriptor from it (a decorator library) would then construct the implementation and skip the forwarder.
The descriptor's own `Implementation` stays what the composition document and the start check read.

## Consequences

- A module's hosted service that reads its own tables works under enforcement without code; one that read another module's
  private table under the application's role (which held no right on it anyway) is refused as before.
- Every module hosted service of a host that enforces module boundaries is wrapped; a host that checks
  `hostedService is TConcrete` in its own code sees the wrapper.
- A module that opens its own connection gets a warning in every build until it uses the session or suppresses the warning
  with a reason. Samples and the module template build without it.
- Development against a container's default `postgres` login logs the warning at every start, which is true and cheap.
- The startup check opens one connection beside the start of a host that enforces module boundaries.
- The boundary's documentation says what it is for and what it does not try to stop.

## Rejected alternatives

- **Covering every path at run time.** Wrapping the `DbDataSource`, intercepting every `DbConnection` and every EF Core
  context, or refusing a connection without module code would sandbox the process from itself. It cannot be complete (raw
  sockets, another driver, a second data source), it costs every statement of every host, and it breaks the deliberate uses
  (bulk tools, maintenance) the framework has no reason to forbid.
- **Refusing to start under a superuser login,** in Production or everywhere. The framework's paths are held to the roles
  whatever the login is (ADR-0172); only code that goes around the session is not, and that code is warned at build time.
  A refusal would make a deployment fail over a setting the operator may have no say in.
- **No check at all, documentation only.** The superuser login and the `new DbContext` are exactly the accidents the
  boundary is for; a sentence in a page nobody reads at the moment of the mistake does not prevent them.
- **`ELMOD028` as an error.** A deliberate connection is legitimate; an error would force a suppression on code that is
  right, and teach teams to suppress the whole rule.
- **Reporting every `DbConnection` construction.** A module that reads a file with an in-memory SQLite connection, or talks
  to an outside system's database, does not go around its own boundary; the rule names the application's data source and
  Npgsql's connection.
- **Hosted services registered by hand covered by scanning the container.** The container does not say which module a type
  belongs to without the generator's membership rule; a type the generator registers it knows.
